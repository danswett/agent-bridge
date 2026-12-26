using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Core;

// Who drives each session's turn: the person, or an agent acting through the host (the purple
// edge). agent-ha-bridge's Set-DaemonDriverPending and Get-BridgeDriverFromState, kept once for the
// whole host, so its own clients (Session.Driver) and the Home Assistant connector's cards (the
// activity sensor's driver attribute) can never disagree about a session.
//
// A press, answer, reply or launch arms the driver: it shows at once, and the next turn to start
// within the arm window is the arm's. A turn that starts with no arm, or after it lapsed, is the
// person's: that is someone typing at the machine. So an agent's edge stays until the person takes
// the session back, by answering or replying from anywhere or by typing in its window.
public sealed class SessionDrivers
{
    public const string Human = "human";
    public const string Agent = "agent";

    readonly ConcurrentDictionary<string, SessionDriver> drivers = new(StringComparer.Ordinal);

    // DriverArmSeconds: an arm left by a press stops counting for the next turn after this long,
    // since the turn it was for is not coming.
    public TimeSpan Arm { get; init; } = TimeSpan.FromSeconds(600);

    // A session's shown driver changed outside a transcript change (a press armed it), with the
    // session's id. Raised on the caller's thread, after the change; a handler that throws is
    // ignored, so it cannot undo a press.
    public event Action<string>? Changed;

    // Set by the SessionSource that observes every session for this record, from the transcript
    // as it is read. Anyone else then only arms and reads: a second observer may hold an older
    // or budget-trimmed snapshot, and would take it for another turn. Without one (a connector
    // over a source of its own), the connector observes, and forgets a session once it has gone.
    public bool SourceObserves { get; set; }

    public SessionDriver For(string id) => drivers.GetOrAdd(id, i => new SessionDriver(this, i));

    // The session has gone.
    public void Forget(string id) => drivers.TryRemove(id, out _);

    // The driver as Session.Driver carries it: Agent with its principal, or null for the person.
    public (DriverKind? Kind, string? Principal) Shown(string id) => drivers.TryGetValue(id, out var d) ? d.Shown : (null, null);

    // How many times the session has been armed: a result that comes back after another arm is
    // older than it, and must not replace it. Zero for a session with no record, which this never
    // creates (the id may be anything a device sent).
    public long GenerationOf(string id) => drivers.TryGetValue(id, out var d) ? d.Generation : 0;

    // A person's answer or reply from a device took the session back, unless something armed it
    // since `generation`, which is then the later input. Checked and applied under the record's own
    // lock, so a press in between cannot be overwritten. An answer continues the turn it was asked
    // in, so it arms nothing for the next prompt; a reply arms the prompt it is.
    public void TakeBack(string id, DateTimeOffset now, long generation, bool answer)
    {
        SessionDriver d;
        if (!drivers.TryGetValue(id, out var known))
        {
            if (generation != 0) { return; }
            d = For(id);
        }
        else { d = known; }
        d.ApplyIf(Human, answer ? null : now, generation);
    }

    // A person answered or replied from a device: the turn is theirs, as if typed at the machine.
    public void ArmPerson(string id, DateTimeOffset now) => For(id).ArmDriver(Human, now);

    internal void Raise(string id)
    {
        if (Changed is not { } handlers) { return; }
        foreach (var handler in handlers.GetInvocationList().Cast<Action<string>>())
        {
            try { handler(id); }
            catch (Exception) { }
        }
    }
}

// One session's driver and the arm left for its next turn. Every member takes the lock, since the
// connector arms it from its passes while the session source reads it on its own.
public sealed partial class SessionDriver
{
    readonly SessionDrivers owner;
    readonly string id;
    readonly Lock gate = new();
    // As the Home Assistant card reads it: "agent", "human", or what a reply-card publish named.
    string driver = SessionDrivers.Human;
    string? principal;
    DateTimeOffset? pendingAt;
    string? turnKey;
    // The prompt an agent's reply or launch sent (userMessageFrom, #489), and whether a turn it
    // started is still waiting for it. Known by the prompt itself (its record, else its words), not
    // by turn: Codex counts a turn before its text arrives, and a turn no prompt started (a notice)
    // changes the count but not the prompt, so a turn key handed one prompt's sender to another.
    // By record where the parser knows it, so the same words sent by the person and by an agent are
    // two prompts.
    string? agentPrompt;
    string? agentPromptLabel;
    bool awaitingAgentPrompt;
    string? awaitingLabel;
    string? armedLabel;
    string? lastMessage;
    // The words an agent's reply was sent with, where the arm knows them (Expect): only a prompt
    // that starts with them is the agent's. A prompt the person typed while it was on its way, read
    // in the same refresh, is then theirs rather than taken for the agent's.
    string? expected;
    // An arm whose words are still to come (a press of Send, before the box is read): until they
    // are known, no prompt is taken for the agent's, so one the person typed meanwhile stays theirs.
    bool wordsToCome;
    // The transcript's prompt count at the last look: more than one new prompt in one read, and which
    // of them an arm was for cannot be told, so none is taken for the agent's.
    int? lastPrompts;
    // An agent's launch: its opening turn, the prompt it launched with, is the agent's, and the arm
    // is for that turn alone. The opening turn may be here already (the session registered before
    // its launch was reported), so it is looked for as well as waited for; the turn after it is
    // whoever's it is. Without a prompt there is no opening turn, and the arm waits for the first,
    // as a press's does. A resume already shows a prompt from before the launch, possibly the
    // person's in the very words the launch sends: the one shown when the arm was set is never the
    // launch's, and the arm waits for the next.
    string? openingPrompt;
    bool openingResumed;
    string? openingSeen;
    long generation;
    // Inbox mail the host took custody of for an inbox-owned (headless) session, by its exact framed words, each with its sender's label:
    // the keeper delivers it later, in order, and nothing is typed for an arm to watch. A new prompt that is one of these words is the agent's;
    // each is spent once. Keyed by the mail's request id: the same words mailed twice are expected twice, and a retry of one request is one
    // expectation (a spent one is not expected again). Bounded, oldest out, and forgotten after ExpectedFor.
    readonly List<(string Words, string? Label, DateTimeOffset At, string Key)> expectedMail = [];
    readonly List<(string Key, DateTimeOffset At)> spentMail = [];
    internal const int MaxExpectedMail = 64;
    internal static readonly TimeSpan ExpectedFor = TimeSpan.FromHours(6);

    internal SessionDriver(SessionDrivers owner, string id)
    {
        this.owner = owner;
        this.id = id;
    }

    public string Driver { get { lock (gate) { return driver; } } }

    public long Generation { get { lock (gate) { return generation; } } }

    public string? Principal { get { lock (gate) { return principal; } } }

    // When the arm for the next turn was left, or null when there is none.
    public DateTimeOffset? PendingAt
    {
        get { lock (gate) { return pendingAt; } }
        set { lock (gate) { pendingAt = value; if (value is null) { expectedPrompts.RemoveAll(p => p.Send == expectedSend); } } }
    }

    public (DriverKind? Kind, string? Principal) Shown
    {
        get { lock (gate) { return ShownLocked(); } }
    }

    (DriverKind?, string?) ShownLocked() => driver == SessionDrivers.Agent ? (DriverKind.Agent, principal) : (null, null);

    // Whether the session's latest prompt is one an agent sent through the host: the turn it
    // started was an agent's reply's or launch's. An answer continues a turn rather than starting
    // one, so it never makes the prompt before it the agent's.
    public bool PromptIsAgents
    {
        get => PromptSender.IsAgent;
    }

    // Display text captured with the send arm, not identity or the current driver's principal.
    public (bool IsAgent, string? Label) PromptSender
    {
        get { lock (gate) { return agentPrompt is not null && agentPrompt == lastMessage ? (true, agentPromptLabel) : (false, null); } }
    }

    // A reply or a press of Send: shown at once, and armed for the prompt it is. With its words,
    // where they are known, in the same step: a refresh between the two would find the arm with
    // nothing to compare against. wordsToCome: they will be known later (Expect).
    // label: what the host's delivery knows of the sender from the verified envelope, shown as the
    // prompt's sender; without one it is the principal, as for the Home Assistant connector.
    // Returns the send it armed, for Expect and Retire to name it after a later arm replaced it.
    public long ArmDriver(string by, DateTimeOffset now, string? agentPrincipal = null, string? words = null, bool wordsToCome = false, string? label = null) =>
        Swap(by, now, agentPrincipal, null, false, words, wordsToCome, null, label).Generation;

    // The whole launch, opening turn included, before anyone hears of it: a source told first
    // would observe an opening turn already here without spending the arm on it. Its words are
    // what any prompt must be to be the launch's, the opening turn or the next.
    public void ArmLaunch(DateTimeOffset at, string? prompt, bool resumed, string? agentPrincipal = null) =>
        Apply(SessionDrivers.Agent, at, agentPrincipal, prompt is { Length: > 0 } ? Collapse(prompt) : null, resumed, prompt, false, null);

    // An agent's mail the inbox took custody of (LiteDeliver's inbox path): its prompt, when the keeper delivers it, is the agent's. The driver
    // shown is not changed: no keys go, and the person may type at the machine meanwhile.
    // True when this call added the expectation (not a retry of a request already expected or spent): only then may WithdrawAgentPrompt
    // take it back.
    public bool ExpectAgentPrompt(DateTimeOffset now, string request, string words, string? agentPrincipal, string? label)
    {
        if (string.IsNullOrEmpty(request) || Collapse(words) is not { Length: > 0 } said) { return false; }
        lock (gate)
        {
            expectedMail.RemoveAll(e => now - e.At >= ExpectedFor);
            spentMail.RemoveAll(e => now - e.At >= ExpectedFor);
            if (expectedMail.Exists(e => e.Key == request) || spentMail.Exists(e => e.Key == request)) { return false; }
            expectedMail.Add((said, Limits.KeepStart(label ?? agentPrincipal, Limits.UserMessageLabel), now, request));
            if (expectedMail.Count > MaxExpectedMail) { expectedMail.RemoveAt(0); }
            return true;
        }
    }

    // Mail expected before the inbox answered that the inbox then took no custody of: it will never be delivered, so it is not expected.
    // Only that request: other mail in the same words stays expected.
    public void WithdrawAgentPrompt(string request)
    {
        lock (gate) { expectedMail.RemoveAll(e => e.Key == request); }
    }

    // An answer continues the turn it was asked in: that turn is the answerer's from now on, and
    // nothing is left armed, so the next prompt is whoever's it is. An arm left for the next prompt
    // would wear the agent's edge onto the person's own prompt typed at the machine.
    public void Answered(string by, string? agentPrincipal = null) => Apply(by, null, agentPrincipal, null, false, null, false, null);

    internal void ApplyIf(string by, DateTimeOffset? pending, long generation) => Apply(by, pending, null, null, false, null, false, generation);

    // The words the reply armed for is being sent with, once they are known (a press of Send arms
    // before the box is read). For the arm pending now; a later arm forgets them. send: the send
    // the words are for; once another arm replaced it, only that send's own expectation takes them.
    public void Expect(string text, long? send = null)
    {
        lock (gate)
        {
            if (send is { } s && s != expectedSend)
            {
                var own = expectedPrompts.FindIndex(p => p.Send == s);
                if (own >= 0 && Collapse(text) is { Length: > 0 } words) { expectedPrompts[own] = expectedPrompts[own] with { Words = words }; }
                return;
            }
            if ((pendingAt is not null || wordsToCome) && Collapse(text) is { Length: > 0 } said)
            {
                var index = expectedPrompts.FindIndex(p => p.Send == expectedSend);
                if (index >= 0) { expectedPrompts[index] = expectedPrompts[index] with { Words = said }; }
                else if (pendingAt is { } at && driver == SessionDrivers.Agent && openingPrompt is null) { ExpectPrompt(expectedSend, at, said, armedLabel); }
                (expected, wordsToCome) = (said, false);
            }
        }
    }

    void Apply(string by, DateTimeOffset? pending, string? agentPrincipal, string? opening, bool resumed, string? words, bool toCome, long? onlyAt, string? label = null) =>
        Swap(by, pending, agentPrincipal, opening, resumed, words, toCome, onlyAt, label);

    // What the arm replaced and the generation it made, taken in the same step as the arm itself, so
    // Restore(saved, generation) puts back only while nothing armed or took the driver since.
    // notify: false arms without raising Changed, for a caller inside a typing fence that a synchronous recommit could wait on; the source
    // still attributes the prompt when it observes the turn (the mailbox doorbell, AttributedDoorbellComposer).
    public (Saved Before, long Generation) ArmAgent(DateTimeOffset now, string? agentPrincipal, string words, string? label, bool notify = true) =>
        Swap(SessionDrivers.Agent, now, agentPrincipal, null, false, words, false, null, label, notify);

    (Saved Before, long Generation) Swap(string by, DateTimeOffset? pending, string? agentPrincipal, string? opening, bool resumed, string? words, bool toCome, long? onlyAt, string? label = null, bool notify = true)
    {
        bool changed;
        Saved was;
        long made;
        lock (gate)
        {
            if (onlyAt is { } g && generation != g) { return default; }
            was = new Saved(driver, principal, pendingAt, expected, wordsToCome, armedLabel, expectedSend);
            var before = ShownLocked();
            var nextExpected = words is null ? null : Collapse(words) is { Length: > 0 } said ? said : null;
            var nextLabel = by == SessionDrivers.Agent && pending is not null ? Limits.KeepStart(label ?? agentPrincipal, Limits.UserMessageLabel) : null;
            if (by == SessionDrivers.Agent && pending is { } at && opening is null && (nextExpected is not null || toCome))
            { ExpectPrompt(generation + 1, at, nextExpected, nextLabel); }
            expected = nextExpected;
            wordsToCome = toCome && expected is null;
            driver = by;
            principal = by == SessionDrivers.Agent ? agentPrincipal : null;
            armedLabel = nextLabel;
            pendingAt = pending;
            openingPrompt = opening;
            openingResumed = resumed;
            openingSeen = resumed ? lastMessage : null;
            generation++;
            expectedSend = generation;
            made = generation;
            changed = before != ShownLocked();
        }
        if (changed && notify) { owner.Raise(id); }
        return (was, made);
    }

    // The driver and its arm as they are, to be put back when an arm turns out to be for nothing.
    public readonly record struct Saved(string Driver, string? Principal, DateTimeOffset? Pending, string? Expected = null, bool WordsToCome = false, string? Label = null, long Send = 0);

    // Keeps a waiting arm waiting (docs/message-delivery.md, #3856): moves only its time, so the words, the principal and the label stay as they were and nothing new is granted.
    // Only the arm of that generation, and only while it is still waiting; one spent, replaced or put back is left as it is.
    public bool KeepArm(DateTimeOffset now, long onlyAt)
    {
        lock (gate)
        {
            if (generation != onlyAt || pendingAt is null) { return false; }
            pendingAt = now;
            return true;
        }
    }

    public Saved Save() { lock (gate) { return new Saved(driver, principal, pendingAt, expected, wordsToCome, armedLabel, expectedSend); } }

    // onlyAt: put back only while the arm of that generation is still waiting for its prompt; one that was
    // spent, or replaced by a later arm, is left as it is. Its own send's words go either way: every caller
    // restores a send whose words will not reach the agent (LiteDeliver's failed delivery, an untyped doorbell,
    // an empty Send press), so they must not claim a later prompt.
    public void Restore(Saved saved, long? onlyAt = null, bool notify = true)
    {
        bool changed;
        lock (gate)
        {
            expectedPrompts.RemoveAll(p => p.Send == (onlyAt ?? expectedSend));
            if (onlyAt is { } g && (generation != g || pendingAt is null)) { return; }
            var before = ShownLocked();
            (awaitingAgentPrompt, awaitingLabel) = (false, null);
            (driver, principal, pendingAt, expected, wordsToCome, armedLabel, expectedSend) = (saved.Driver, saved.Principal, saved.Pending, saved.Expected, saved.WordsToCome, saved.Label, saved.Send);
            generation++;
            changed = before != ShownLocked();
        }
        if (changed && notify) { owner.Raise(id); }
    }

    // The session as it is now. A new turn (a new message from the person or an agent) decides who
    // drives it: the arm that was waiting for it, or nobody, and then the person at the machine
    // does. Otherwise a launch's opening turn, once seen, spends its arm. Returns whether the shown
    // driver changed; it raises nothing, since whoever observes is about to show the session.
    // prompt: which prompt the session's userMessage is (SessionTracker.PromptKey); without one, its
    // words stand for it.
    // prompts: the transcript's prompt count (SessionTracker.Prompts), where the source knows it.
    public bool Observe(Session full, DateTimeOffset now, TimeSpan arm, string? prompt = null, int? prompts = null, bool discarded = false)
    {
        // A turn is a prompt started: TurnCount counts those whose turn has finished, one fewer
        // while one is in progress, so an agent's turn ending is no new turn. The count alone: its
        // text can come in a record of its own after it (Codex's task_started, then user_message),
        // and must not read as a second prompt. Text only where there is no count.
        var turn = full.Activity.TurnCount is { } n
            ? (n + (full.Status is SessionStatus.Working or SessionStatus.Waiting ? 1 : 0)).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "\n" + full.Activity.UserMessage;
        lock (gate)
        {
            if (!owner.SourceObserves) { expectedPrompts.Clear(); }
            var before = ShownLocked();
            var added = prompts is { } count && lastPrompts is { } was ? count - was : 0;
            var waited = awaitingAgentPrompt;
            if (turnKey is not null && turnKey != turn)
            {
                if (pendingAt is not { } at || now - at >= arm)
                {
                    driver = SessionDrivers.Human;
                    principal = null;
                }
                awaitingAgentPrompt = driver == SessionDrivers.Agent;
                awaitingLabel = armedLabel;
                pendingAt = null;
                // Codex can start the turn before its launch prompt has arrived.
                if (Prompt(full, prompt) != lastMessage) { openingPrompt = null; }
            }
            // A new prompt the count did not show, since a notice's uncounted turn was running when
            // it came: the arm waiting for the next prompt is for this one.
            else if (turnKey is not null && pendingAt is { } armed && now - armed < arm && openingPrompt is null
                && Prompt(full, prompt) is { } next && next != lastMessage)
            {
                awaitingAgentPrompt = driver == SessionDrivers.Agent;
                awaitingLabel = armedLabel;
                pendingAt = null;
            }
            else if (openingPrompt is { } opening && !(openingResumed && openingSeen is not null && Prompt(full, prompt) == openingSeen))
            {
                // The launch's own opening line (InboxLaunchPrompt, #5942) comes before its words; taken off, they are what was launched.
                var message = full.Activity.UserMessage is { } m ? Collapse(InboxLaunchPrompt.Strip(m)) : "";
                var head = opening[..Math.Min(80, opening.Length)];
                if (message.StartsWith(head, StringComparison.Ordinal) || (!openingResumed && full.Activity.TurnCount >= 1))
                {
                    // Spent either way, but the prompt is the launch's only when it is the one shown,
                    // its words exactly: the person may have sent another before the launch was
                    // reported, and one that only begins like it ("Fix the build, but do not deploy")
                    // is still theirs.
                    if (driver == SessionDrivers.Agent && Matches(opening, InboxLaunchPrompt.Strip(full.Activity.UserMessage ?? ""), Cut(full.Activity.UserMessage)))
                    {
                        (agentPrompt, agentPromptLabel, awaitingAgentPrompt) = (Prompt(full, prompt), armedLabel, false);
                    }
                    pendingAt = null;
                    openingPrompt = null;
                }
            }
            // The agent's turn's own text: the first message it brings that is new.
            // More than one prompt since the last look (an agent's and the person's in one read), or
            // another after the one awaited began: which is the arm's cannot be told, so neither is. Nor when prompt evidence was
            // discarded: the person's prompt in the arm's own words may be among the lost.
            if (added > 1 || (waited && added > 0) || discarded) { awaitingAgentPrompt = false; }
            // A wordless arm cannot tell its own prompt from one the loss hid, so the loss spends it (#10018).
            if (discarded && expected is null && !wordsToCome) { pendingAt = null; }
            var said = Prompt(full, prompt);
            if (awaitingAgentPrompt && said is not null && said != lastMessage && Sent(full))
            {
                (agentPrompt, agentPromptLabel, awaitingAgentPrompt) = (said, awaitingLabel, false);
            }
            // A new prompt that is expected inbox mail, word for word: the agent's, with its sender; spent.
            else if (said is not null && said != lastMessage && expectedMail.Count > 0 && full.Activity.UserMessage is { } shown)
            {
                expectedMail.RemoveAll(e => now - e.At >= ExpectedFor);
                var i = expectedMail.FindIndex(e => MailMatches(e.Words, shown));
                if (i >= 0)
                {
                    (agentPrompt, agentPromptLabel) = (said, expectedMail[i].Label);
                    spentMail.Add((expectedMail[i].Key, now));
                    if (spentMail.Count > MaxExpectedMail) { spentMail.RemoveAt(0); }
                    expectedMail.RemoveAt(i);
                }
            }
            if (prompts is not null) { lastPrompts = prompts; }
            lastMessage = said;
            turnKey = turn;
            return before != ShownLocked();
        }
    }

    // Words as delivery types them (InjectableText.Collapse, LaunchProtocol.Flatten): a control
    // character or a line or paragraph separator is a space, a lone surrogate U+FFFD. Then runs of
    // whitespace are one space and the ends are trimmed. Kept as delivery's, or a reply with an
    // escape in it is recorded as other words than were expected and shown as the person's.
    static string Collapse(string text)
    {
        var typed = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                typed.Append(c).Append(text[++i]);
                continue;
            }
            typed.Append(char.IsSurrogate(c) ? '\uFFFD'
                : char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Control
                    or System.Globalization.UnicodeCategory.LineSeparator
                    or System.Globalization.UnicodeCategory.ParagraphSeparator ? ' ' : c);
        }
        return Regex.Replace(typed.ToString(), @"\s+", " ").Trim();
    }

    // Whether the prompt shown is the one the arm expected, when it knows what to expect.
    bool Sent(Session full) => expected is null ? !wordsToCome : Matches(expected, full.Activity.UserMessage);

    // Whether a prompt shown is these words: exactly, or after the attachments delivery puts before
    // them ("@<path>" mentions, Codex's "[Image #n]" placeholders, which it runs together). Or,
    // where the shown prompt was cut to its limit, their start.
    // Whether a shown prompt was cut to its limit: judged on the prompt as shown, before any opening line is taken off it.
    static bool Cut(string? shown) => shown is not null && System.Text.Encoding.UTF8.GetByteCount(shown) >= Limits.UserMessage - 4;

    static bool Matches(string words, string? shown, bool? cut = null, string? normalized = null)
    {
        if (shown is null) { return false; }
        // The words as they are first: a reply may itself begin with "@README.md" or "[Image #1]".
        var said = normalized ?? Collapse(shown);
        if (said == words) { return true; }
        // Then only what delivery put before them, whole: nothing of the reply's own is taken off.
        if (said.EndsWith(" " + words, StringComparison.Ordinal) && Attachments().IsMatch(said[..^(words.Length + 1)])) { return true; }
        // Cut to its limit, the shown prompt is the start of what was sent.
        return (cut ?? Cut(shown))
            && (words.StartsWith(said, StringComparison.Ordinal)
                || Enumerable.Range(1, said.Length - 1).Any(i => said[i - 1] == ' ' && Attachments().IsMatch(said[..(i - 1)]) && words.StartsWith(said[i..], StringComparison.Ordinal)));
    }

    // Inbox mail is delivered as its own words, one text block, nothing put before them: exactly those words, or (a long message's prompt cut
    // to its limit) their start. Never Matches' attachment branch: a person's "@file <the words>" is the person's.
    static bool MailMatches(string words, string shown)
    {
        var said = Collapse(shown);
        return said == words || Cut(shown) && said.Length > 0 && words.StartsWith(said, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"^(?:@\S+|(?:\[Image #\d+\])+)(?: (?:@\S+|(?:\[Image #\d+\])+))*$")]
    private static partial Regex Attachments();

    static string? Prompt(Session full, string? prompt) =>
        full.Activity.UserMessage is null ? null : prompt ?? Collapse(full.Activity.UserMessage);
}
