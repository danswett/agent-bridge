using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.App.Core;

// Another of the account's machines' updates (#51, docs/protocol/v1-update.md): what it runs, a
// newer release once a check has found one, what its app is doing about it, how the last update
// ended, and Check and Install. Install asks that machine's app to install the latest release as
// soon as it is downloaded, over turns and questions (#6504, #6496): its host
// and app restart then, and the outcome comes back here. That machine's host lets only a
// person's device ask (this app is one) and none at all when it is read-only; it is then not
// listed, as it offers no updates.
public sealed class MachineUpdateViewModel : Observable
{
    readonly Machine machine;
    readonly TimeProvider time;
    bool busy;
    bool nowInFlight;
    bool nowStarted;
    string? nowRequest;
    bool requestNote;
    string? note;
    UpdateState? replyState;
    UpdateState? replyOf;
    long replyConnection;

    public MachineUpdateViewModel(Machine machine, TimeProvider time)
    {
        this.machine = machine;
        this.time = time;
    }

    public string Key => machine.Key;
    public string Name => machine.Name;
    bool ReplyCurrent => replyConnection == machine.Host.ConnectionNumber && ReferenceEquals(replyOf, machine.Host.Update);
    UpdateState? State => replyState is not null && ReplyCurrent ? replyState : machine.Host.Update;

    // The host's own line for an update held back for a question waiting (AutoUpdater.QuestionLine).
    const string QuestionLinePrefix = "Update ready \u00b7 ";

    public string StatusText
    {
        get
        {
            if (State is not { } s) { return ""; }
            if (!s.Installer) { return Line(s.Unavailable ?? "its app is not running, so it cannot update now"); }
            // "Needs you" (#800) is the host's own line, in whatever phase: an update waited past
            // six hours is never left to the log alone.
            if (s.Waiting is { } held && held.StartsWith("Needs you", StringComparison.Ordinal)) { return Words.Sentence(held); }
            // So is the line of an update held back for a question waiting (Creative on #719,
            // 6674096426): its exact words.
            if (s.Waiting is { } question && question.StartsWith(QuestionLinePrefix, StringComparison.Ordinal)) { return question; }
            return s.Phase switch
            {
                UpdatePhase.Checking => "Checking for updates\u2026",
                UpdatePhase.Downloading => $"Downloading {s.Available ?? "the update"}{(s.Progress is { } p ? $" ({p}%)" : "")}\u2026",
                UpdatePhase.Installing => $"Installing {s.Available ?? "the update"}: its app and host restart\u2026",
                UpdatePhase.Waiting => $"Update ready \u00b7 {s.Available ?? "the update"} \u00b7 {Line(s.Waiting ?? "a session is busy")}",
                _ when s.Available is { } next => $"{next} is available (running {s.Current}).",
                // No check has finished there yet (automatic updates off, or the first one failed):
                // nothing newer found is not the same as nothing newer.
                _ when s.CheckedAt is null => $"Running {s.Current}; not checked for updates yet.",
                _ => $"Up to date: {s.Current}, checked {Words.Ago(s.CheckedAt.Value, time.GetUtcNow())}.",
            };
        }
    }

    // How the last update asked for, or installed by itself, ended.
    public string? LastText => State?.Last is not { } l ? null : machine.NowPresses.Contains(l.Request) ? l.Outcome switch
    {
        UpdateOutcome.Updated => l.To is { } to ? $"Updated to {to}." : "Updated.",
        UpdateOutcome.Current => "Already up to date.",
        _ => UpdateNowWords.NotUpdated(l.Code, State?.UpdateNowAt, failed: l.Outcome == UpdateOutcome.Failed),
    } : l.Outcome switch
    {
        UpdateOutcome.Updated => $"Updated from {l.From} to {l.To} {Words.Ago(l.At, time.GetUtcNow())}.",
        UpdateOutcome.Current => $"Already up to date when asked {Words.Ago(l.At, time.GetUtcNow())}.",
        UpdateOutcome.Refused => $"Not updated: {Words.Sentence(l.Reason ?? "refused")}",
        _ => $"The update failed: {Words.Sentence(l.Reason ?? "no reason given")}",
    };
    public bool HasLast => LastText is not null;
    public string? LastAnnouncement => State?.Last is { } last && machine.NowPresses.Contains(last.Request)
        && (!nowStarted || last.Request == nowRequest) ? LastText : null;

    // What the last press came to.
    string? CannotUpdateNow => State is { Available: not null, CanUpdateNow: false, RequestNow: false } s
        ? s.UpdateNowWhy == UpdateNowWhy.OldApp ? "Update now needs a newer app there."
            : UpdateNowWords.Reason(s.UpdateNowWhy, s.UpdateNowAt) ?? "Update now isn't available on this machine." : null;
    public string? Note => requestNote && !ReplyCurrent ? CannotUpdateNow : note ?? CannotUpdateNow;
    public bool HasNote => Note is not null;
    public string StatusAnnouncement => State switch
    {
        { Phase: UpdatePhase.Downloading } s => s.Progress >= 100 ? $"{Name}: Download finished." : $"{Name}: Downloading {s.Available ?? "the update"}.",
        { Phase: UpdatePhase.Installing } => $"{Name}: {UpdateNowWords.Restarting}",
        _ => "",
    };

    bool Settled => State is { Installer: true, Phase: UpdatePhase.Idle };
    public bool CanCheck => !busy && Settled && !held;

    // Held by an Update all machines run (#7774): its own Check would race the run's wait for the check under way.
    bool held;
    internal bool Held { get => held; set { if (held != value) { held = value; Raise(nameof(CanCheck)); } } }
    public bool CanInstall => !busy && Settled && State?.Available is not null;
    public string InstallName => $"Install {State?.Available ?? "the update"} on {Name}";
    public string CheckName => $"Check {Name} for updates";
    public string UpdateNowName => $"Update {State?.Available ?? "the update"} now on {Name}";
    public Func<MachineUpdateNowChoice, string, SignedCommand?>? SignNow { get; init; }

    MachineUpdateNowPrompt? nowPrompt;
    UpdateState? nowState;
    long nowConnection;
    long nowSnapshot;
    bool nowWasCurrent;
    // The press last taken and its connection: the one whose answer may ask again, consumed by the
    // next PrepareNow whatever it is, and withdrawn by CancelNow.
    (MachineUpdateNowChoice Choice, long Connection)? nowTaken;
    bool retired;
    public bool CanUpdateNow => !nowInFlight && NowAvailable;
    // For Update all machines: the last press's request once sent and the machine's answer to it (null: none heard), the state as
    // shown, and whether a check is under way there (its turn waits for it).
    internal string? NowRequest => nowRequest;
    internal UpdateCommandResult? NowResult { get; private set; }
    internal UpdateState? Shown => State;
    internal bool Checking => busy || State?.Phase == UpdatePhase.Checking || CheckAsked;
    internal bool NowInFlight => nowInFlight;
    // A check the machine accepted, until it is seen to finish (#8208). The host answers with its last reported state before its
    // app takes the ask, so that answer says nothing: the check ends with a newer checkedAt, a last naming it, or its request
    // seen and then gone (v1-update.md), or with the connection.
    (string Request, long Connection, DateTimeOffset? CheckedAt, bool Seen)? asked;
    bool CheckAsked => asked is { } a && a.Connection == machine.Host.ConnectionNumber && machine.Host.Update is var s
        && s?.Last?.Request != a.Request && s?.CheckedAt == a.CheckedAt && !(a.Seen && s?.Request != a.Request);
    bool NowAvailable => !retired && !busy && !machine.IsLocal && !machine.Offline
        && machine.Host.State == LinkState.Connected && machine.Host.Can(UpdateProtocol.Capability)
        && State is { CanUpdateNow: true, Available: not null };
    bool NowCurrent => NowAvailable && ReferenceEquals(State, nowState) && machine.Host.ConnectionNumber == nowConnection
        && machine.Host.Sessions.Snapshots == nowSnapshot && machine.Current == nowWasCurrent;

    // Preparation only: the UI/send slice consumes a choice, never sends from this model. again: the
    // machine's answer to the press of; only confirm, or policy-unreadable once to the press last
    // taken (#3307), asks again.
    public MachineUpdateNowPrompt? PrepareNow(UpdateCommandResult? again = null, MachineUpdateNowChoice? of = null)
    {
        Close();
        var taken = nowTaken;
        nowTaken = null;
        if (!NowAvailable) { return null; }
        var confirm = again is { Outcome: UpdateAck.Confirm };
        var policy = again is { Outcome: UpdateAck.Refused, Code: UpdateCode.PolicyUnreadable };
        var ours = taken is { } t && ReferenceEquals(t.Choice, of) && t.Choice.Release == State?.Available
            && t.Connection == machine.Host.ConnectionNumber;
        if ((again is not null && !confirm && !policy) || (policy && (!ours || of!.Unchecked))) { return null; }
        var uncheckedPolicy = again is not null && ours && (policy || of!.Unchecked);
        var state = confirm ? again!.State : policy ? again!.State ?? State : State;
        if (state is not { CanUpdateNow: true, Available: { } release } || release != State?.Available) { return null; }
        var b = UpdateNowWords.Read(state.Busy);
        if (!machine.Current) { b = b with { Unknown = true }; }
        var sheet = confirm || uncheckedPolicy || !UpdateNowWords.Quiet(b)
            ? UpdateNowWords.Sheet(Name, b, id => machine.Host.Sessions.Get(id) is { } s
                ? string.IsNullOrEmpty(s.Title) ? "Untitled session" : s.Title : null, uncheckedPolicy)
            : null;
        nowState = State;
        nowConnection = machine.Host.ConnectionNumber;
        nowSnapshot = machine.Host.Sessions.Snapshots;
        nowWasCurrent = machine.Current;
        return nowPrompt = new(release, sheet, uncheckedPolicy);
    }

    public MachineUpdateNowChoice? TakeNow(MachineUpdateNowPrompt prompt, bool confirmed = false)
    {
        if (!ReferenceEquals(prompt, nowPrompt)) { return null; }
        if (!NowCurrent || prompt.Cancelled || (prompt.Sheet is not null && !confirmed)) { CancelNow(); return null; }
        nowPrompt = null;
        var choice = new MachineUpdateNowChoice(prompt.Release, prompt.Sheet is { } sheet ? UpdateNowWords.AcceptOf(sheet.Busy) : null, prompt.Unchecked);
        nowTaken = (choice, nowConnection);
        return choice;
    }

    public void CancelNow()
    {
        nowTaken = null;
        Close();
    }

    void Close()
    {
        var prompt = nowPrompt;
        nowPrompt = null;
        if (prompt is not null) { prompt.Cancel(); }
    }

    internal void Retire() { retired = true; CancelNow(); }

    public void Check() { if (!held) { _ = AskAsync(UpdateProtocol.Check); } }
    public void Install() => _ = AskAsync(UpdateProtocol.Install);

    public async Task InstallNowAsync(Func<MachineUpdateNowPrompt, Task<bool>> confirm)
    {
        if (busy || nowInFlight) { return; }
        nowInFlight = true;
        (nowStarted, nowRequest) = (true, null);
        NowResult = null;
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(55), time);
        requestNote = false;
        note = null;
        try
        {
            var prompt = PrepareNow();
            Changed();
            while (prompt is not null)
            {
                if (prompt.Sheet is not null && !await confirm(prompt).WaitAsync(TimeSpan.FromSeconds(40), time, budget.Token))
                {
                    if (prompt.Cancelled) { note = UpdateNowWords.NotSent; }
                    return;
                }
                budget.Token.ThrowIfCancellationRequested();
                var request = Guid.NewGuid().ToString();
                if (TakeNow(prompt, confirmed: true) is not { } choice
                    || SignNow?.Invoke(choice, request) is not { } signed)
                { note = UpdateNowWords.NotSent; return; }
                nowRequest = request;
                var result = await SendAsync(UpdateProtocol.Install, new UpdateCommand { Now = signed }, budget.Token);
                NowResult = result;
                if (result is not { Outcome: UpdateAck.Confirm }) { return; }
                prompt = PrepareNow(result, choice);
            }
            note = CannotUpdateNow ?? UpdateNowWords.NotSent;
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException or InvalidOperationException
            or System.Runtime.InteropServices.COMException)
        {
            note = $"{Name} did not take it: {Words.Sentence(e.Message)}";
        }
        finally { nowInFlight = false; CancelNow(); Changed(); }
    }

    // The machine's answer: Accepted, its app takes it from there; or why not.
    public Task AskAsync(string op) => SendAsync(op, new UpdateCommand(Guid.NewGuid().ToString()));

    async Task<UpdateCommandResult?> SendAsync(string op, UpdateCommand command, CancellationToken ct = default)
    {
        if (busy) { return null; }
        busy = true;
        requestNote = false;
        note = null;
        Changed();
        try
        {
            var before = machine.Host.Update;
            var connection = machine.Host.ConnectionNumber;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15), time);
            using var dispatch = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            var result = await machine.Host.ReadAsync<UpdateCommandResult>(op, command, TimeSpan.FromSeconds(15), dispatch.Token).WaitAsync(dispatch.Token);
            if (result.Outcome == UpdateAck.Confirm && (retired || connection != machine.Host.ConnectionNumber || !ReferenceEquals(before, machine.Host.Update)))
            { note = UpdateNowWords.NotSent; return null; }
            // A later event or reconnect always outranks the state returned by this press.
            if (result.Outcome == UpdateAck.Accepted && (result.State is not null || command.Now is not null)
                && connection == machine.Host.ConnectionNumber && ReferenceEquals(before, machine.Host.Update))
            {
                replyState = result.State;
                replyOf = before;
                replyConnection = connection;
            }
            if (op == UpdateProtocol.Check && result.Outcome == UpdateAck.Accepted && connection == machine.Host.ConnectionNumber)
            {
                asked = (command.Request!, connection, before?.CheckedAt, false);
                asked = CheckAsked ? asked.Value with { Seen = machine.Host.Update?.Request == command.Request } : null;
            }
            requestNote = result.Outcome == UpdateAck.Accepted && command.Now is not null && result.State is null or { Phase: UpdatePhase.Idle };
            note = result.Outcome == UpdateAck.Accepted ? requestNote ? "Update requested." : null
                : command.Now is not null ? result.Outcome == UpdateAck.Confirm ? null : UpdateNowWords.NotUpdated(result.Code, result.RetryAt ?? State?.UpdateNowAt)
                : Line(string.IsNullOrWhiteSpace(result.Reason) ? "it refused" : result.Reason);
            return result;
        }
        catch (Exception e) when (e is IOException or HostErrorException or TimeoutException or OperationCanceledException or InvalidOperationException
            or System.Text.Json.JsonException or ObjectDisposedException or MessageTooLargeException
            or System.Net.WebSockets.WebSocketException or System.Net.Sockets.SocketException)
        {
            note = command.Now is not null && e is (IOException or TimeoutException or OperationCanceledException or System.Text.Json.JsonException or ObjectDisposedException
                or System.Net.WebSockets.WebSocketException or System.Net.Sockets.SocketException)
                ? "Update not confirmed: the request may have reached the machine. Check its status before trying again."
                : $"{Name} did not take it: {Words.Sentence(e.Message)}";
            return null;
        }
        finally { busy = false; Changed(); }
    }

    // A line of its own, which a host's reason (written to follow a colon) starts.
    static string Line(string s)
    {
        var t = Words.Sentence(s);
        return t.Length > 0 ? char.ToUpperInvariant(t[0]) + t[1..] : t;
    }

    // The machine's state changed, or a second passed (the "checked 3 minutes ago").
    internal void Changed()
    {
        if (!NowCurrent) { Close(); }
        if (asked is { } a) { asked = !CheckAsked ? null : a with { Seen = a.Seen || machine.Host.Update?.Request == a.Request }; }
        Raise(nameof(CanUpdateNow));
        Raise(nameof(Name));
        Raise(nameof(StatusText));
        Raise(nameof(StatusAnnouncement));
        Raise(nameof(LastText));
        Raise(nameof(LastAnnouncement));
        Raise(nameof(HasLast));
        Raise(nameof(Note));
        Raise(nameof(HasNote));
        Raise(nameof(CanCheck));
        Raise(nameof(CanInstall));
        Raise(nameof(InstallName));
        Raise(nameof(CheckName));
        Raise(nameof(UpdateNowName));
    }
}

public sealed class MachineUpdateNowPrompt(string release, UpdateNowSheet? sheet, bool uncheckedPolicy = false) : Observable
{
    public string Release { get; } = release;
    public UpdateNowSheet? Sheet { get; } = sheet;
    public bool Unchecked { get; } = uncheckedPolicy;
    public bool Cancelled { get; private set; }
    internal void Cancel() { Cancelled = true; Raise(nameof(Cancelled)); }
}

public sealed record MachineUpdateNowChoice(string Release, UpdateBusy? Accept, bool Unchecked = false);
