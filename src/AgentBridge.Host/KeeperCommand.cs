using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Inbox.Adapters.Copilot;
using AgentBridge.Inbox.Keeper;
using AgentBridge.Inbox.Launch;
using AgentBridge.Inbox.Store;
using AgentBridge.Local;
using AgentBridge.Transport;
using Backlog = (int Count, int Urgent, System.Guid? Oldest, System.DateTimeOffset? Since);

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
            since = t?.Since.ToString("O", CultureInfo.InvariantCulture), held = t?.Held ?? 0, urgent = t?.Urgent ?? 0, epoch = t?.Epoch?.ToString("D") };
        // One link to the host, reconnected after a host restart (KeeperLink): registered again, its session named again.
        var link = new KeeperLink(async c =>
            {
                var connected = await LocalClient.ConnectAsync(endpoint, ct: c);
                try { await connected.HelloAsync(c); return connected; }
                catch { await connected.DisposeAsync(); throw; }
            },
            async (again, c) => ReadAck(await again.CallAsync(KeeperRegisterOp.Op, Registration(), ct: c)).Refused, error.WriteLine)
        {
            Raise = async (over, code, c) => Refusal(await over.CallAsync(KeeperAttentionOp.Op, new { request = launch.RequestId.ToString("D"), code }, ct: c), "recorded"),
        };
        using var linked = new CancellationTokenSource();
        await link.ConnectAsync(default);
        KeeperHostDetails? host = null;
        KeeperRuntimeSlot<AcpRuntime>? runtimes = null;
        Task? linking = null;
        KeeperSchedules? schedules = null;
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
                    AcpRuntime Follow(AcpRuntime r) { _ = r.Exited.ContinueWith(t => { if (r == runtimes?.Current) { exited.TrySetResult(t.Result); } }, TaskScheduler.Default); return r; }
                    var runtime = Follow(AcpRuntime.Start(info));
                    KeeperRuntimeSlot<AcpRuntime> slot = new(runtime);
                    runtimes = slot;
                    // The adapter starts the one reader (NegotiateAsync); a second would race it on the runtime's output.
                    var acp = new AcpClient(runtime) { Trace = runtime.Trace }; // one trace: frames and stderr in the order they came
                    // Headless ask_user Q3: forms are offered, and each one opened is reported to the host (keeper.question) to be answered through the inbox.
                    var adapter = new CopilotAcpAdapter(acp, launch.WorkingDirectory, resume: launch.Resume, forms: true) { NegotiateWithin = NegotiateWithin };
                    var forms = new KeeperQuestionReports(launch.RequestId, () => adapter.SessionId, adapter.RuntimeEpoch, () => link.Current, error.WriteLine, adapter: adapter);
                    // #8288 row 1 (N1b): the runtime's schedules go to the keeper's ledger, which outlives the runtime's memory.
                    schedules = new KeeperSchedules();
                    adapter.Scheduled += schedules.Post;
                    // Kept to the end: the finally below writes every notice already raised before the keeper exits (#8303 GUsFm/HH_9i).
                    _ = schedules.RunAsync(() => InboxStore.Open(host!.Store, host.Account, () => DateTimeOffset.UtcNow), error.WriteLine, linked.Token);
                    linking = link.RunAsync(linked.Token);
                    // #7218 F1: the runtime's progress for an operation wakes the drain, which persists it into the durable receipt. The link's
                    // events outlive any one host connection, so these wakes do too.
                    _ = KeeperServe.WakeOnProgressAsync(adapter.SubscribeAsync(0, linked.Token), link.Wakes, linked.Token);
                    _ = KeeperServe.LogFaultsAsync(adapter.SubscribeAsync(0, linked.Token), error.WriteLine, linked.Token, runtime.Trace.Since);
                    _ = KeeperServe.RaiseFaultsAsync(adapter.SubscribeAsync(0, linked.Token), link.RaiseAsync, linked.Token);
                    _ = forms.RunAsync(adapter.SubscribeAsync(0, linked.Token), linked.Token);
                    // A turn that never ends holds every later prompt while all still looks alive: said in the host's log, never silent. #8600:
                    // the count is the session's whole backlog, not only the one prompt ACP holds while the drain's pass waits on it.
                    KeeperDrain? opened = null;
                    Backlog? Backlog() => Read(() => Volatile.Read(ref opened));
                    _ = KeeperWatch.RunAsync(() => Behind(adapter.Running, Backlog), () => DateTimeOffset.UtcNow, error.WriteLine,
                        KeeperWatch.Every, KeeperWatch.After, linked.Token, () => Backlog() is { Oldest: { } o, Since: { } s } ? (o, s) : null);
                    // And told to the host, so its fleet list can say mail is held behind the turn (FABLE-TURNS-REVIEW step 1).
                    _ = KeeperTurnReport.RunAsync(() => Behind(adapter.TurnReport, Backlog),
                        () => { try { return link.Current; } catch (InvalidOperationException) { return null; } },
                        async (t, c) => Refusal(await link.Current.CallAsync(KeeperTurnReport.Op, Turn(t), ct: c), "reported"),
                        () => DateTimeOffset.UtcNow, error.WriteLine, KeeperTurnReport.Every, linked.Token);
                    // N1c (§11.3): a loaded session's schedules are made again in this runtime before any held mail is released. #9337: only once
                    // the session is named and its drain owned (the drain's start), since a rearm may send a prompt at once.
                    async Task Rearm(string loaded, CancellationToken c)
                    {
                        if (launch.Resume is not null) { await schedules.RearmAsync(loaded, adapter.RuntimeEpoch, DateTimeOffset.UtcNow, adapter.Arm).WaitAsync(c); }
                    }
                    var code = await KeeperServe.RunAsync(adapter.NegotiateAsync, () => adapter.SessionId, exited.Task,
                        // Each connection the session is named on (reconnects too) is told the forms still open.
                        (session, c) => link.NameAsync(async (over, c2) =>
                        {
                            var ack = await over.CallAsync(KeeperSessionOp.Op, Naming(session), ct: c2);
                            if (Refusal(ack, "committed") is { } refused) { return refused; }
                            // This connection's host says in its ack whether it takes what a form asks, and closes (KeeperQuestionReports).
                            await forms.ReportAllAsync(over, c2, KeeperQuestionReports.TakesContent(ack));
                            return null;
                        }, c),
                        session => Drain(host!, session, adapter, schedules, Reload, error, d => Volatile.Write(ref opened, d))?.Before(c => Rearm(session, c)),
                        link.Events, slot.EndAsync, ct,
                        e => error.WriteLine($"keeper: drain pass failed: {e.GetType().Name}"),
                        // The runtime exiting before the session to resume was loaded is a failed resume too (§7.6: exit 9 and its line).
                        exit => launch.Resume is null || adapter.SessionId is not null ? exit : NotLoaded($"acp:runtime-exited ({exit})"));
                    if (code != KeeperServe.NoSession || adapter.ResumeFailure is not { } why) { return code; }
                    return NotLoaded(why);
                    async Task<Guid?> Reload(Func<Guid, Task> rearm, CancellationToken c)
                    {
                        try
                        {
                            return await adapter.ReloadAsync(async c2 => new AcpClient(await slot.ReplaceAsync(() => Follow(AcpRuntime.Start(info)), c2)), rearm, c);
                        }
                        catch (Exception e)
                        {
                            error.WriteLine($"keeper: reloading the session failed: {e.GetType().Name}");
                            exited.TrySetResult(-1);
                            await slot.EndAsync(); // #8312 HnAI1: a failed reload ends its replacement, which fails the requests still waiting on it
                            throw;
                        }
                    }
                    int NotLoaded(string reason)
                    {
                        error.WriteLine($"{KeeperServe.ResumeFailedCode} keeper: session {launch.Resume} was not loaded: {Plain(reason)}");
                        return KeeperServe.ResumeFailed;
                    }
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
            try { if (runtimes is not null) { await runtimes.EndAsync(); } }
            catch (Exception e) { error.WriteLine($"keeper: closing the runtime failed: {e.GetType().Name}"); }
            // The runtime has stopped raising schedules: the ones it raised are written before the store goes (#8303 GUsFm/HH_9i).
            try { if (schedules is not null && !await schedules.CompleteAsync(TimeSpan.FromSeconds(10))) { error.WriteLine("keeper: schedules not all recorded before exit (timeout)"); } }
            catch (Exception e) { error.WriteLine($"keeper: recording schedules failed: {e.GetType().Name}"); }
            // The link's last connection goes with it.
            linked.Cancel();
            try { if (linking is not null) { await linking; } else { await link.Current.DisposeAsync(); } }
            catch (Exception e) { error.WriteLine($"keeper: closing the host link failed: {e.GetType().Name}"); }
        }
    }

    // The agent's words on the one line the host keys on: no line breaks or control characters, at most 200 characters.
    internal static string Plain(string reason)
    {
        var plain = new string([.. reason.Select(c => char.IsControl(c) ? ' ' : c)]);
        return plain.Length <= 200 ? plain : plain[..200];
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

    // #8600: what a turn holds is the session's whole backlog, not only the one prompt ACP holds while the drain's pass waits on it, urgent
    // mail counted with it. The backlog is read only while the runtime holds a prompt; when the drain is gone (keeper end) or its read fails,
    // the runtime's own counts stand.
    internal static Backlog? Read(Func<KeeperDrain?> drain)
    {
        try { return drain()?.Backlog; }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    internal static KeeperTurn? Behind(KeeperTurn? turn, Func<Backlog?> backlog) =>
        turn is { Held: > 0 } t && backlog() is { } b ? t with { Held = Math.Max(t.Held, b.Count), Urgent = Math.Max(t.Urgent, b.Urgent) } : turn;

    internal static (string Turn, DateTimeOffset Since, int Held)? Behind((string Turn, DateTimeOffset Since, int Held)? running, Func<Backlog?> backlog) =>
        running is { Held: > 0 } r && backlog() is { } b ? r with { Held = Math.Max(r.Held, b.Count) } : running;

    static readonly TimeSpan ReloadPoll = TimeSpan.FromSeconds(1);

    static KeeperDrainHandle? Drain(KeeperHostDetails host, string session, CopilotAcpAdapter adapter, KeeperSchedules schedules,
        Func<Func<Guid, Task>, CancellationToken, Task<Guid?>> reload, TextWriter error, Action<KeeperDrain> opened)
    {
        var store = InboxStore.Open(host.Store, host.Account, () => DateTimeOffset.UtcNow);
        var drain = KeeperDrain.TryOpen(Path.Combine(host.Store, "drain-locks"), store, host.Account, session, adapter, () => DateTimeOffset.UtcNow);
        if (drain is null) { store.Dispose(); return null; }
        opened(drain);
        // N1d (§11.3): each pass also restarts the runtime and reloads the session for a schedule cancelled in the store, once no turn runs,
        // and re-arms the rest.
        return KeeperDrainHandle.Of(drain, DrainEvery, e => error.WriteLine($"keeper: drain pass failed: {e.GetType().Name}")).Then(c =>
        {
            _ = schedules.ReloadIfPendingAsync(session, reload, adapter.Arm, () => DateTimeOffset.UtcNow, ReloadPoll, c);
            return Task.CompletedTask;
        }, DrainEvery);
    }

}
