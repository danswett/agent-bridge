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
// --nonce <n> --cwd <path> --permissions ask|allowAll [--model <m>] [--resume <session>]`, which only the host starts (KeeperProcesses, nothing inherited). The keeper
// enters its own kill-on-close job, registers over the host pipe (the host knows it by the pipe's pid and start time, and its protocol
// version), starts Copilot over ACP with the launch's permissions, names its session (keeper.session) before any prompt, then drains that
// session's inbox (KeeperDrain) on each host wake and on its timer until the runtime exits or the host ends it. The launch's account was put
// in its environment by the host at spawn, so no token crosses the pipe. INERT until r-t: nothing spawns it yet.
public static class KeeperCommand
{
    static readonly TimeSpan DrainEvery = TimeSpan.FromSeconds(30);
    // F25 #7807: a `copilot --acp` that never answers initialize or session/new ends this keeper (and its runtime) rather than living forever
    // unnamed. Under the host's own give-up (HeadlessLauncher CommitWait + KeeperGiveUp), so the keeper's own exit is normally what the host sees.
    internal static readonly TimeSpan NegotiateWithin = TimeSpan.FromMinutes(3);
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
        HostLog.OpenFile(Path.Combine(root, profile, "logs", "host.log"));
        error = new KeeperLog(error, launch.RequestId);

        // Held for the life of the process, never disposed here: closing the keeper's own kill-on-close job ends the keeper itself.
        Job = KeeperRuntimeJob.Create();
        var endpoint = LocalEndpoint.For(Path.Combine(root, profile));
        object Registration() => new { request = launch.RequestId.ToString("D"), nonce = launch.Nonce.ToString("D"), version = KeeperRegisterOp.Version };
        object Naming(string session) => new { request = launch.RequestId.ToString("D"), session };
        object Turn(KeeperTurn? t) => new { request = launch.RequestId.ToString("D"), turn = t?.Turn,
            since = t?.Since.ToString("O", CultureInfo.InvariantCulture), held = t?.Held ?? 0, urgent = t?.Urgent ?? 0 };
        // One link to the host, reconnected after a host restart (KeeperLink): registered again, its session named again.
        var link = new KeeperLink(async c =>
            {
                var connected = await LocalClient.ConnectAsync(endpoint, ct: c);
                try { await connected.HelloAsync(c); return connected; }
                catch { await connected.DisposeAsync(); throw; }
            },
            async (again, c) => ReadAck(await again.CallAsync(KeeperRegisterOp.Op, Registration(), ct: c)).Refused, error.WriteLine);
        using var linked = new CancellationTokenSource();
        await link.ConnectAsync(default);
        KeeperHostDetails? host = null;
        AcpRuntime? runtime = null;
        Task? linking = null;
        try
        {
            return await KeeperMain.RunAsync(launch, Environment.ProcessId.ToString(CultureInfo.InvariantCulture), Job.EnterSelf,
                a => AcpRuntime.Copilot(host!.Copilot, a.WorkingDirectory, a.Model),
                async (request, nonce, _, ct) =>
                {
                    (host, var refused) = ReadAck(await link.Current.CallAsync(KeeperRegisterOp.Op, Registration(), ct: ct));
                    return refused;
                },
                async (info, ct) =>
                {
                    // N1d: the runtime a reload starts replaces this one; only the current runtime's exit ends the keeper.
                    var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                    AcpRuntime Follow(AcpRuntime r) { _ = r.Exited.ContinueWith(t => { if (r == runtime) { exited.TrySetResult(t.Result); } }, TaskScheduler.Default); return r; }
                    runtime = Follow(AcpRuntime.Start(info));
                    // The adapter starts the one reader (NegotiateAsync); a second would race it on the runtime's output.
                    var acp = new AcpClient(runtime);
                    var adapter = new CopilotAcpAdapter(acp, launch.WorkingDirectory, resume: launch.Resume) { NegotiateWithin = NegotiateWithin };
                    // Headless ask_user Q3: each form opened is reported to the host (keeper.question); forms are offered once the host answers them.
                    var forms = new KeeperQuestionReports(launch.RequestId, () => adapter.SessionId, adapter.RuntimeEpoch, () => link.Current, error.WriteLine);
                    // #8288 row 1 (N1b): the runtime's schedules go to the keeper's ledger, which outlives the runtime's memory.
                    var schedules = new KeeperSchedules();
                    adapter.Scheduled += schedules.Post;
                    _ = schedules.RunAsync(() => InboxStore.Open(host!.Store, host.Account, () => DateTimeOffset.UtcNow), error.WriteLine, linked.Token);
                    linking = link.RunAsync(linked.Token);
                    // #7218 F1: the runtime's progress for an operation wakes the drain, which persists it into the durable receipt. The link's
                    // events outlive any one host connection, so these wakes do too.
                    _ = KeeperServe.WakeOnProgressAsync(adapter.SubscribeAsync(0, linked.Token), link.Wakes, linked.Token);
                    _ = forms.RunAsync(adapter.SubscribeAsync(0, linked.Token), linked.Token);
                    // A turn that never ends holds every later prompt while all still looks alive: said in the host's log, never silent.
                    _ = KeeperWatch.RunAsync(() => adapter.Running, () => DateTimeOffset.UtcNow, error.WriteLine, KeeperWatch.Every, KeeperWatch.After, linked.Token);
                    // And told to the host, so its fleet list can say mail is held behind the turn (FABLE-TURNS-REVIEW step 1).
                    _ = KeeperTurnReport.RunAsync(() => adapter.TurnReport, () => { try { return link.Current; } catch (InvalidOperationException) { return null; } },
                        async (t, c) => Refusal(await link.Current.CallAsync(KeeperTurnReport.Op, Turn(t), ct: c), "reported"),
                        () => DateTimeOffset.UtcNow, error.WriteLine, KeeperTurnReport.Every, linked.Token);
                    var code = await KeeperServe.RunAsync(async c =>
                        {
                            await adapter.NegotiateAsync(c);
                            // N1c (§11.3): a loaded session's schedules are made again in this runtime before any held mail is released.
                            if (launch.Resume is not null && adapter.SessionId is { } loaded)
                            {
                                await schedules.RearmAsync(loaded, adapter.RuntimeEpoch, DateTimeOffset.UtcNow, adapter.Arm).WaitAsync(c);
                            }
                        }, () => adapter.SessionId, exited.Task,
                        // Each connection the session is named on (reconnects too) is told the forms still open.
                        (session, c) => link.NameAsync(async (over, c2) =>
                        {
                            if (Refusal(await over.CallAsync(KeeperSessionOp.Op, Naming(session), ct: c2), "committed") is { } refused) { return refused; }
                            await forms.ReportAllAsync(over, c2);
                            return null;
                        }, c),
                        session => Drain(host!, session, adapter, schedules, Reload, error), link.Events, async () => { if (runtime is { } r) { await r.DisposeAsync(); } }, ct,
                        e => error.WriteLine($"keeper: drain pass failed: {e.GetType().Name}"));
                    if (code != KeeperServe.NoSession || adapter.ResumeFailure is not { } why) { return code; }
                    async Task<Guid?> Reload(CancellationToken c)
                    {
                        try
                        {
                            return await adapter.ReloadAsync(async c2 =>
                            {
                                var old = runtime!;
                                runtime = null;
                                await old.DisposeAsync();
                                return new AcpClient(runtime = Follow(AcpRuntime.Start(info)));
                            }, c);
                        }
                        catch (Exception e)
                        {
                            error.WriteLine($"keeper: reloading the session failed: {e.GetType().Name}");
                            exited.TrySetResult(-1);
                            throw;
                        }
                    }
                    error.WriteLine($"{KeeperServe.ResumeFailedCode} keeper: session {launch.Resume} was not loaded: {why}");
                    return KeeperServe.ResumeFailed;
                });
        }
        catch (Exception e) when (e is IOException or TimeoutException or JsonException or HostErrorException or LocalRefusedException or InvalidOperationException
            or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            error.WriteLine($"keeper: {e.GetType().Name}: {e.Message}");
            return 6;
        }
        finally
        {
            // Cleanup never masks the keeper's exit code: a failure here is logged, and the code (or the exception) above stands.
            try { if (runtime is not null) { await runtime.DisposeAsync(); } }
            catch (Exception e) { error.WriteLine($"keeper: closing the runtime failed: {e.GetType().Name}"); }
            // The link's last connection goes with it.
            linked.Cancel();
            try { if (linking is not null) { await linking; } else { await link.Current.DisposeAsync(); } }
            catch (Exception e) { error.WriteLine($"keeper: closing the host link failed: {e.GetType().Name}"); }
        }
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

    static readonly TimeSpan ReloadPoll = TimeSpan.FromSeconds(1);

    static KeeperDrainHandle? Drain(KeeperHostDetails host, string session, CopilotAcpAdapter adapter, KeeperSchedules schedules,
        Func<CancellationToken, Task<Guid?>> reload, TextWriter error)
    {
        var store = InboxStore.Open(host.Store, host.Account, () => DateTimeOffset.UtcNow);
        var drain = KeeperDrain.TryOpen(Path.Combine(host.Store, "drain-locks"), store, host.Account, session, adapter, () => DateTimeOffset.UtcNow);
        if (drain is null) { store.Dispose(); return null; }
        var handle = KeeperDrainHandle.Of(drain, DrainEvery, e => error.WriteLine($"keeper: drain pass failed: {e.GetType().Name}"));
        // N1d (§11.3): a wake also restarts the runtime and reloads the session for a schedule cancelled in the store, once no turn runs,
        // and re-arms the rest.
        return handle with { Drain = async c =>
        {
            await handle.Drain(c);
            _ = schedules.ReloadIfPendingAsync(session, reload, adapter.Arm, () => DateTimeOffset.UtcNow, ReloadPoll, c);
        } };
    }

}
