using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Inbox.Adapters.Codex;
using AgentBridge.Inbox.Adapters.Copilot;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Keeper;
using AgentBridge.Inbox.Launch;
using AgentBridge.Inbox.Store;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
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
    // #9043: inside the host's ResumeWait (2 min), so a refused claim is the keeper's answer, not the host's timeout.
    internal static readonly TimeSpan ResumeClaimWithin = TimeSpan.FromSeconds(60), ResumeClaimPoll = TimeSpan.FromMilliseconds(500);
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
        AcpRuntime? runtime = null;
        Task? linking = null;
        // #8616: held for as long as this keeper runs its session, so no host's resumable retention archives it from under the runtime.
        var keep = new KeeperSessionHold(SessionSourceOptions.ForCurrentUser().CopilotHome);
        FileStream? claimed = null;
        KeeperSchedules? schedules = null;
        try
        {
            return await KeeperMain.RunAsync(launch, Environment.ProcessId.ToString(CultureInfo.InvariantCulture), Job.EnterSelf,
                a => Runtime(a, host!),
                async (request, nonce, _, ct) =>
                {
                    (host, var refused) = ReadAck(await link.Current.CallAsync(KeeperRegisterOp.Op, Registration(), ct: ct));
                    return refused;
                },
                async (info, ct) =>
                {
                    if (await HoldResumeAsync(keep, launch.Resume, error.WriteLine, ct) is { } unheld) { return unheld; }
                    // #9043: a resume claims its session's drain lock before it loads the session, so it never loads alongside a keeper an
                    // update left alive (that one holds the lock until it exits). Still held past the bound, the resume fails closed.
                    if (launch.Resume is { } resuming)
                    {
                        claimed = await KeeperDrain.ClaimAsync(Path.Combine(host!.Store, "drain-locks"), host.Account, resuming, ResumeClaimWithin, ResumeClaimPoll, ct);
                        if (claimed is null) { return NotLoaded("drain-lock-held: another keeper still holds this session"); }
                    }
                    runtime = AcpRuntime.Start(info);
                    // The adapter starts the one reader (NegotiateAsync); a second would race it on the runtime's output.
                    IInboxAdapter adapter;
                    Func<string?> sessionId, resumeFailure = () => null, modeRefusal = () => null;
                    KeeperQuestionReports? forms = null;
                    CopilotAcpAdapter? copilot = null;
                    TaskCompletionSource? closed = null;
                    if (launch.Agent == KeeperArguments.Codex)
                    {
                        // X4 (K2): the Codex runtime. Its model, mode and permissions are the thread's. Its open questions are not
                        // reported to the host yet: keeper.question and the host's answer route know Copilot's forms only, and
                        // Codex is wired into them once they have landed (Chief's ruling, Dec 16).
                        // #8065 r5063903571: its transport closing halts the keeper too, as Copilot's does (#8600).
                        var shut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var codex = CodexAdapter(launch, runtime, () => shut.TrySetResult());
                        (adapter, sessionId, closed) = (codex, () => codex.SessionId, shut);
                    }
                    else
                    {
                        var acp = new AcpClient(runtime) { Trace = runtime.Trace }; // one trace: frames and stderr in the order they came
                        // #8600: the ACP transport closing with the runtime alive halts the keeper instead of wedging it with a prompt held.
                        var shut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        acp.Closed += () => shut.TrySetResult();
                        closed = shut;
                        // Headless ask_user Q3: forms are offered unless the person turned agents.headless.forms off (L1; the ack's forms, on when absent),
                        // and each one opened is reported to the host (keeper.question) to be answered through the inbox.
                        var c = new CopilotAcpAdapter(acp, launch.WorkingDirectory, resume: launch.Resume, forms: host!.Forms)
                        {
                            NegotiateWithin = NegotiateWithin, Options = new(launch.Model, launch.Effort, launch.Mode, launch.Context),
                            AllowAll = launch.Permissions == AcpPermissions.AllowAll,
                            Log = line => error.WriteLine(line.StartsWith("acp:", StringComparison.Ordinal) ? $"keeper: {line}" : $"keeper: launch option not applied: {line}"),
                            // #8288 row 16: the session's turns, kept beside its store for the host's session.history.
                            Transcript = new KeeperTranscript(Path.Combine(host!.Store, KeeperTranscript.Folder)),
                        };
                        (copilot, adapter, sessionId, resumeFailure, modeRefusal) = (c, c, () => c.SessionId, () => c.ResumeFailure, () => c.ModeRefusal);
                        forms = new KeeperQuestionReports(launch.RequestId, sessionId, c.RuntimeEpoch, () => link.Current, error.WriteLine, adapter: c);
                        // #8288 row 1 (N1b): the runtime's schedules go to the keeper's ledger, which outlives the runtime's memory.
                        schedules = new KeeperSchedules();
                        c.Scheduled += schedules.Post;
                        // Kept to the end: the finally below writes every notice already raised before the keeper exits (#8303 GUsFm/HH_9i).
                        _ = schedules.RunAsync(() => InboxStore.Open(host!.Store, host.Account, () => DateTimeOffset.UtcNow), error.WriteLine, linked.Token);
                    }
                    linking = link.RunAsync(linked.Token);
                    // #7218 F1: the runtime's progress for an operation wakes the drain, which persists it into the durable receipt. The link's
                    // events outlive any one host connection, so these wakes do too.
                    _ = KeeperServe.WakeOnProgressAsync(adapter.SubscribeAsync(0, linked.Token), link.Wakes, linked.Token);
                    _ = KeeperServe.LogFaultsAsync(adapter.SubscribeAsync(0, linked.Token), error.WriteLine, linked.Token, runtime.Trace.Since);
                    _ = KeeperServe.RaiseFaultsAsync(adapter.SubscribeAsync(0, linked.Token), link.RaiseAsync, linked.Token);
                    if (forms is not null) { _ = forms.RunAsync(adapter.SubscribeAsync(0, linked.Token), linked.Token); }
                    KeeperDrain? opened = null;
                    Backlog? Backlog() => Read(() => Volatile.Read(ref opened));
                    // Copilot's adapter reports its running turn; the Codex adapter does not yet, so a Codex keeper has no such watch or report.
                    if (copilot is { } watched)
                    {
                        // A turn that never ends holds every later prompt while all still looks alive: said in the host's log, never silent. #8600:
                        // the count is the session's whole backlog, not only the one prompt ACP holds while the drain's pass waits on it.
                        _ = KeeperWatch.RunAsync(() => Behind(watched.Running, Backlog), () => DateTimeOffset.UtcNow, error.WriteLine,
                            KeeperWatch.Every, KeeperWatch.After, linked.Token, () => Backlog() is { Oldest: { } o, Since: { } s } ? (o, s) : null);
                        // And told to the host, so its fleet list can say mail is held behind the turn (FABLE-TURNS-REVIEW step 1), with the oldest op
                        // waiting and since when (#8600), and the session's context use once the runtime says both its parts (N10b, #9758).
                        _ = KeeperTurnReport.RunAsync(() => Behind(watched.TurnReport, Backlog),
                            () => watched.Usage is { Used: { } used, Size: { } size } u ? new KeeperUsage(used, size, u.LastCall, u.Total) : null,
                            // N2b (#8288 row 2): and the session's slash commands, once the runtime lists them.
                            () => KeeperTurnReport.Commands(watched.Commands),
                            // N9 (#8288 row 9): and the background work the session still runs.
                            () => watched.BackgroundWork,
                            // N6b (#8288 row 6): and the form it has open, none said as Guid.Empty.
                            () => watched.OpenForm ?? Guid.Empty,
                            () => { try { return link.Current; } catch (InvalidOperationException) { return null; } },
                            async (t, u, l, b, q, c) => Refusal(await link.Current.CallAsync(KeeperTurnReport.Op, KeeperTurnReport.Payload(launch.RequestId, t, u, KeeperEndIfBetween.Ends, l, b, q), ct: c), "reported"),
                            () => DateTimeOffset.UtcNow, error.WriteLine, KeeperTurnReport.Every, linked.Token);
                    }
                    // N1c (§11.3): a loaded session's schedules are made again in this runtime before any held mail is released. #9337: only once
                    // the session is named and its drain owned (the drain's start), since a rearm may send a prompt at once.
                    async Task Rearm(string loaded, CancellationToken c)
                    {
                        if (launch.Resume is not null && copilot is { } cp) { await schedules!.RearmAsync(loaded, cp.RuntimeEpoch, DateTimeOffset.UtcNow, cp.Arm).WaitAsync(c); }
                    }
                    var code = await KeeperServe.RunAsync(adapter.NegotiateAsync, sessionId, runtime.Exited,
                        // Each connection the session is named on (reconnects too) is told the forms still open.
                        async (session, c) => await HoldNamedAsync(keep, session, error.WriteLine, c) ?? await link.NameAsync(async (over, c2) =>
                        {
                            var ack = await over.CallAsync(KeeperSessionOp.Op, Naming(session), ct: c2);
                            if (Refusal(ack, "committed") is { } refused) { return refused; }
                            // This connection's host says in its ack whether it takes what a form asks, and closes (KeeperQuestionReports).
                            if (forms is not null) { await forms.ReportAllAsync(over, c2, KeeperQuestionReports.TakesContent(ack)); }
                            return null;
                        }, c),
                        session => Drain(host!, session, adapter, error, d => Volatile.Write(ref opened, d), Take(ref claimed, session == launch.Resume))?.Before(c => Rearm(session, c)),
                        link.Events, async () => await runtime.DisposeAsync(), ct,
                        e => error.WriteLine($"keeper: drain pass failed: {e.GetType().Name}"),
                        // The runtime exiting before the session to resume was loaded is a failed resume too (§7.6: exit 9 and its line).
                        exit => launch.Resume is null || sessionId() is not null ? exit : NotLoaded($"acp:runtime-exited ({exit})"),
                        // #9148: the Copilot adapter ends between turns on request (ends: if-between in each report above), decided under its prompt gate.
                        copilot is { } between ? (Func<CancellationToken, Task<bool>>?)(c => KeeperEndIfBetween.AnswerAsync(launch.RequestId, () => (between.TryCloseBetweenTurns(out var open), open),
                            async (data, c2) => Refusal(await link.Current.CallAsync(KeeperEndIfBetween.Op, data, ct: c2), "taken"), error.WriteLine, c)) : null, closed: closed?.Task);
                    if (code == KeeperServe.TransportClosed)
                    {
                        error.WriteLine($"{KeeperServe.TransportClosedCode} keeper: the ACP transport closed with the runtime still running; the runtime was ended so the host can resume it");
                        return code;
                    }
                    if (code == KeeperServe.NoSession && modeRefusal() is { } mode)
                    {
                        error.WriteLine($"{KeeperServe.ModeRefusedCode} keeper: launch ended before its first prompt: {Plain(mode)}");
                        return KeeperServe.ModeRefused;
                    }
                    if (code != KeeperServe.NoSession || resumeFailure() is not { } why) { return code; }
                    return NotLoaded(why);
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
            claimed?.Dispose();
            // Cleanup never masks the keeper's exit code: a failure here is logged, and the code (or the exception) above stands.
            try { if (runtime is not null) { await runtime.DisposeAsync(); } }
            catch (Exception e) { error.WriteLine($"keeper: closing the runtime failed: {e.GetType().Name}"); }
            // The runtime has stopped raising schedules: the ones it raised are written before the store goes (#8303 GUsFm/HH_9i).
            try { if (schedules is not null && !await schedules.CompleteAsync(TimeSpan.FromSeconds(10))) { error.WriteLine("keeper: schedules not all recorded before exit (timeout)"); } }
            catch (Exception e) { error.WriteLine($"keeper: recording schedules failed: {e.GetType().Name}"); }
            // The link's last connection goes with it.
            linked.Cancel();
            keep.Dispose();
            try { if (linking is not null) { await linking; } else { await link.Current.DisposeAsync(); } }
            catch (Exception e) { error.WriteLine($"keeper: closing the host link failed: {e.GetType().Name}"); }
        }
    }

    // The Codex adapter for a launch: everything the launch chose reaches Codex here and nowhere else (its command line carries
    // nothing): the model, Plan mode, and the permissions as the thread's approval policy.
    internal static CodexAppServerAdapter CodexAdapter(KeeperArguments launch, AgentBridge.Inbox.Adapters.Copilot.IAcpLines lines, Action? closed = null)
    {
        var client = new CodexClient(lines);
        if (closed is not null) { client.Closed += closed; }
        return new(client, launch.WorkingDirectory, model: launch.Model, plan: launch.Plan, approvalPolicy: CodexPermissions.Policy(launch.Permissions))
        { NegotiateWithin = NegotiateWithin };
    }

    // The runtime this launch runs, from what the host's ack named. A Codex launch on a host that named no codex starts nothing.
    internal const string NoCodex = "keeper:host-named-no-codex";
    internal static System.Diagnostics.ProcessStartInfo Runtime(KeeperArguments launch, KeeperHostDetails host) =>
        launch.Agent != KeeperArguments.Codex ? AcpRuntime.Copilot(host.Copilot, launch.WorkingDirectory, launch.Model)
        : host.Codex is { } codex ? AcpRuntime.Codex(codex, launch.WorkingDirectory)
        : throw new InvalidOperationException(NoCodex);

    // #8678 review (fail closed): a resume whose session cannot be held is not loaded (§7.6: exit 9 and its line), never run unheld.
    internal static async Task<int?> HoldResumeAsync(KeeperSessionHold keep, string? resume, Action<string> error, CancellationToken ct)
    {
        if (resume is null || await keep.TakeAsync(resume, ct) is not { } why) { return null; }
        error($"{KeeperServe.ResumeFailedCode} keeper: session {resume} was not loaded: {Plain(why)}");
        return KeeperServe.ResumeFailed;
    }

    // #9593 review: a new session the keeper cannot hold is refused its naming (fail closed), and why is said in the host log.
    internal static async Task<string?> HoldNamedAsync(KeeperSessionHold keep, string session, Action<string> error, CancellationToken ct)
    {
        if (await keep.TakeAsync(session, ct) is not { } why) { return null; }
        error($"keeper: session {session} was not held: {Plain(why)}");
        return why;
    }

    // The agent's words on the one line the host keys on: no line breaks or control characters, at most 200 characters.
    internal static string Plain(string reason)
    {
        var plain = new string([.. reason.Select(c => char.IsControl(c) ? ' ' : c)]);
        return plain.Length <= 200 ? plain : plain[..200];
    }

    // The registration's answer: the host's details on registered, otherwise the refusal reason (null details). The codex path is
    // there only on a host that serves Codex keepers; one that is there and is not a full path is a bad ack, never ignored.
    internal static (KeeperHostDetails? Host, string? Refused) ReadAck(JsonElement reply)
    {
        if (Refusal(reply, "registered") is { } refused) { return (null, refused); }
        var codex = reply.TryGetProperty("codex", out var named) ? named.ValueKind == JsonValueKind.String && named.GetString() is { Length: > 0 } path && Path.IsPathFullyQualified(path) ? path : "" : null;
        // L1: forms is additive (no Version bump); a host from before it sends none, which means on. Any other type is a bad ack.
        var forms = !reply.TryGetProperty("forms", out var f) ? (bool?)true
            : f.ValueKind == JsonValueKind.True ? true : f.ValueKind == JsonValueKind.False ? false : null;
        return forms is { } on && codex != "" && Text(reply, "account") is { Length: > 0 } account
            && Text(reply, "store") is { Length: > 0 } store && Path.IsPathFullyQualified(store)
            && Text(reply, "copilot") is { Length: > 0 } copilot && Path.IsPathFullyQualified(copilot)
            ? (new KeeperHostDetails(account, store, copilot, codex, on), null) : (null, "bad-ack");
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

    // One merge: the report uses KeeperTurnReport.Merge, the code KeeperDrainTests covers (Copilot on #8683).
    internal static KeeperTurn? Behind(KeeperTurn? turn, Func<Backlog?> backlog) => KeeperTurnReport.Merge(turn, backlog);

    internal static (string Turn, DateTimeOffset Since, int Held)? Behind((string Turn, DateTimeOffset Since, int Held)? running, Func<Backlog?> backlog) =>
        running is { Held: > 0 } r && backlog() is { } b ? r with { Held = Math.Max(r.Held, b.Count) } : running;

    // The resume's claim passes to the drain for the session it was taken for; for any other session it is let go.
    static FileStream? Take(ref FileStream? claimed, bool same)
    {
        var taken = claimed;
        claimed = null;
        if (same) { return taken; }
        taken?.Dispose();
        return null;
    }

    static KeeperDrainHandle? Drain(KeeperHostDetails host, string session, IInboxAdapter adapter, TextWriter error, Action<KeeperDrain> opened, FileStream? claimed)
    {
        var store = InboxStore.Open(host.Store, host.Account, () => DateTimeOffset.UtcNow);
        var drain = KeeperDrain.TryOpen(Path.Combine(host.Store, "drain-locks"), store, host.Account, session, adapter, () => DateTimeOffset.UtcNow, claimed);
        if (drain is null) { store.Dispose(); return null; }
        opened(drain);
        return KeeperDrainHandle.Of(drain, DrainEvery, e => error.WriteLine($"keeper: drain pass failed: {e.GetType().Name}"));
    }

}
