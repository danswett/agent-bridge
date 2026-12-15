using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Inbox.Adapters.Copilot;
using AgentBridge.Inbox.Keeper;
using AgentBridge.Inbox.Launch;
using AgentBridge.Inbox.Store;
using AgentBridge.Local;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// L3c of headless launch (inbox-contract §6 and §7.6; Eng's L5 ruling, Dec 13): `agent-bridge-host keeper [--profile <name>] --request <id>
// --nonce <n> --cwd <path> --permissions ask|allowAll [--model <m>]`, which only the host starts (KeeperProcesses, nothing inherited). The keeper
// enters its own kill-on-close job, registers over the host pipe (the host knows it by the pipe's pid and start time, and its protocol
// version), starts Copilot over ACP with the launch's permissions, names its session (keeper.session) before any prompt, then drains that
// session's inbox (KeeperDrain) on each host wake and on its timer until the runtime exits or the host ends it. The launch's account was put
// in its environment by the host at spawn, so no token crosses the pipe. INERT until r-t: nothing spawns it yet.
public static class KeeperCommand
{
    static readonly TimeSpan DrainEvery = TimeSpan.FromSeconds(30);
    static KeeperRuntimeJob? Job;

    public static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter error)
    {
        var rest = args.Skip(1).ToList();
        var profile = "default";
        if (rest.IndexOf("--profile") is var at and >= 0)
        {
            if (at + 1 >= rest.Count || !Identity.IsValidProfile(rest[at + 1])) { error.WriteLine("keeper: --profile needs a profile name"); return 2; }
            profile = rest[at + 1];
            rest.RemoveRange(at, 2);
        }
        KeeperArguments launch;
        try { launch = KeeperArguments.Parse(rest); }
        catch (ArgumentException e) { error.WriteLine($"keeper: {e.Message}"); return 2; }
        if (!OperatingSystem.IsWindows()) { error.WriteLine("keeper: Windows only"); return 2; }

        // Held for the life of the process, never disposed here: closing the keeper's own kill-on-close job ends the keeper itself.
        Job = KeeperRuntimeJob.Create();
        await using var channel = await LocalClient.ConnectAsync(LocalEndpoint.For(Path.Combine(root, profile)));
        await channel.HelloAsync();
        KeeperHostDetails? host = null;
        AcpRuntime? runtime = null;
        try
        {
            return await KeeperMain.RunAsync(launch, Environment.ProcessId.ToString(CultureInfo.InvariantCulture), Job.EnterSelf,
                a => AcpRuntime.Copilot(host!.Copilot, a.WorkingDirectory, a.Model),
                async (request, nonce, _, ct) =>
                {
                    (host, var refused) = ReadAck(await channel.CallAsync(KeeperRegisterOp.Op,
                        new { request = request.ToString("D"), nonce = nonce.ToString("D"), version = KeeperRegisterOp.Version }, ct: ct));
                    return refused;
                },
                async (info, ct) =>
                {
                    runtime = AcpRuntime.Start(info);
                    // The adapter starts the one reader (NegotiateAsync); a second would race it on the runtime's output.
                    var acp = new AcpClient(runtime);
                    var adapter = new CopilotAcpAdapter(acp, launch.WorkingDirectory);
                    var events = Channel.CreateUnbounded<string>();
                    _ = Pump(channel, events.Writer);
                    // #7218 F1: the runtime's progress for an operation wakes the drain, which persists it into the durable receipt.
                    using var progress = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    _ = KeeperServe.WakeOnProgressAsync(adapter.SubscribeAsync(0, progress.Token), events.Writer, progress.Token);
                    try
                    {
                        return await KeeperServe.RunAsync(adapter.NegotiateAsync, () => adapter.SessionId, runtime.Exited,
                            async (session, c) => Refusal(await channel.CallAsync(KeeperSessionOp.Op, new { request = launch.RequestId.ToString("D"), session }, ct: c), "committed"),
                            session => Drain(host!, session, adapter, error), events.Reader, async () => await runtime.DisposeAsync(), ct,
                            e => error.WriteLine($"keeper: drain pass failed: {e.GetType().Name}"));
                    }
                    finally { await progress.CancelAsync(); }
                });
        }
        catch (Exception e) when (e is IOException or TimeoutException or JsonException or HostErrorException or LocalRefusedException or InvalidOperationException
            or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            error.WriteLine($"keeper: {e.GetType().Name}: {e.Message}");
            return 6;
        }
        finally { if (runtime is not null) { await runtime.DisposeAsync(); } }
    }

    // The registration's answer: the host's details on registered, otherwise the refusal reason (null details).
    internal static (KeeperHostDetails? Host, string? Refused) ReadAck(JsonElement reply)
    {
        if (Refusal(reply, "registered") is { } refused) { return (null, refused); }
        return Text(reply, "account") is { Length: > 0 } account
            && Text(reply, "store") is { Length: > 0 } store && Path.IsPathFullyQualified(store)
            && Text(reply, "copilot") is { Length: > 0 } copilot && Path.IsPathFullyQualified(copilot)
            ? (new KeeperHostDetails(account, store, copilot), null) : (null, "bad-ack");
    }

    // Null only when the host answered the op's own success; a refusal's reason; "bad-ack" for anything else, never read as success.
    internal static string? Refusal(JsonElement reply, string success) =>
        reply.ValueKind != JsonValueKind.Object ? "bad-ack"
        : Text(reply, "result") is not { } result ? "bad-ack"
        : result == success ? null
        : result != "refused" ? "bad-ack"
        : reply.TryGetProperty("reason", out var why) && why.ValueKind != JsonValueKind.String ? "bad-ack"
        : Text(reply, "reason") is { Length: > 0 } reason ? reason : "refused";

    static string? Text(JsonElement reply, string name) =>
        reply.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static KeeperDrainHandle? Drain(KeeperHostDetails host, string session, CopilotAcpAdapter adapter, TextWriter error)
    {
        var store = InboxStore.Open(host.Store, host.Account, () => DateTimeOffset.UtcNow);
        var drain = KeeperDrain.TryOpen(Path.Combine(host.Store, "drain-locks"), store, host.Account, session, adapter, () => DateTimeOffset.UtcNow);
        if (drain is null) { store.Dispose(); return null; }
        return KeeperDrainHandle.Of(drain, DrainEvery, e => error.WriteLine($"keeper: drain pass failed: {e.GetType().Name}"));
    }

    // The host's events on this connection, by name; the connection closing ends the pump, not the keeper.
    static async Task Pump(LocalChannel channel, ChannelWriter<string> to)
    {
        try { await foreach (var e in channel.Events.ReadAllAsync()) { await to.WriteAsync(e.Name); } }
        catch (Exception e) when (e is IOException or ObjectDisposedException or ChannelClosedException) { }
        finally { to.TryComplete(); }
    }
}
