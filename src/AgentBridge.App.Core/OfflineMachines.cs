using AgentBridge.Transport;

namespace AgentBridge.App.Core;

// One of the account's machines that is offline, as the relay's roster remembers it (#50,
// docs/protocol/roster.md): its name, when it was last seen, and Forget, which takes two
// presses as End session does. The relay accepts a forget only from a person's device (this
// app is one), and only for a machine that is not connected. A machine that comes back leaves
// the list, and is a new entry, not armed, if it goes again.
public sealed class OfflineMachineViewModel : Observable
{
    public const int ConfirmSeconds = 5;

    readonly Func<string, CancellationToken, Task<string?>> forget;
    readonly TimeProvider time;
    readonly Action? dueMoved;
    string name;
    DateTimeOffset lastSeen;
    string? start;
    DateTimeOffset? armedAt;
    bool busy;
    string? error;

    // dueMoved: NextDue may have moved earlier (an arm), so the app's timer is re-armed.
    public OfflineMachineViewModel(KnownMachine m, Func<string, CancellationToken, Task<string?>> forget, TimeProvider time, Action? dueMoved = null)
    {
        Id = m.Id;
        name = m.Name;
        lastSeen = m.LastSeen;
        start = m.Start;
        this.forget = forget;
        this.time = time;
        this.dueMoved = dueMoved;
    }

    public string Id { get; }
    public string Name => name;
    public DateTimeOffset LastSeen => lastSeen;
    // "Offline", or the plain words for a machine that said how it starts (a VM with no one
    // signed in; a laptop that starts only at sign-in).
    public string Status => StartModes.Words(start);
    public string LastSeenText => $"{Status} \u00b7 last seen {Words.Ago(lastSeen, time.GetUtcNow())}";
    // The Machines page's row says its status above, so its facts start at when.
    public string SeenText => $"Last seen {Words.Ago(lastSeen, time.GetUtcNow())}";
    public bool Armed => armedAt is not null;
    public bool Busy => busy;
    public bool CanForget => !busy;
    public string ForgetText => busy ? "Forgetting\u2026" : Armed ? "Press again to forget" : "Forget";
    // What a screen reader says for the button.
    public string ForgetName => Armed ? $"Forget {name}: press again to confirm, it stops being listed" : $"Forget {name}";
    public string? Error => error;
    public bool HasError => error is not null;

    internal void Update(KnownMachine m)
    {
        if (name != m.Name) { name = m.Name; Raise(nameof(Name)); Raise(nameof(ForgetName)); }
        if (start != m.Start) { start = m.Start; Raise(nameof(Status)); Raise(nameof(LastSeenText)); }
        if (lastSeen == m.LastSeen) { return; }
        lastSeen = m.LastSeen;
        Raise(nameof(LastSeen));
        Raise(nameof(LastSeenText));
        Raise(nameof(SeenText));
        // Seen again since the first press (back and gone again between two looks at the list):
        // a press now confirms nothing about this absence, so it arms again.
        if (armedAt is not null) { armedAt = null; error = null; Changed(); }
    }

    // For the button: PressAsync, whose outcome shows on the entry.
    public void Press() => _ = PressAsync();

    // The first press arms, for ConfirmSeconds; the second, while armed, asks the relay.
    public async Task PressAsync()
    {
        if (busy) { return; }
        // The tick that lapses an arm comes once a second, or later on a busy dispatcher: a
        // press after the deadline arms again, whether or not that tick has come.
        if (armedAt is { } at && time.GetUtcNow() - at >= TimeSpan.FromSeconds(ConfirmSeconds)) { armedAt = null; }
        if (!Armed)
        {
            armedAt = time.GetUtcNow();
            error = null;
            Changed();
            dueMoved?.Invoke();
            return;
        }
        armedAt = null;
        busy = true;
        Changed();
        string? why;
        try { why = await forget(Id, CancellationToken.None); }
        // Whatever the connection threw (a send on a socket that just dropped throws
        // WebSocketException): the press must end, not leave the button stuck on "Forgetting…".
        catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or InvalidOperationException
            or System.Net.WebSockets.WebSocketException or ObjectDisposedException)
        {
            why = "unreachable";
        }
        busy = false;
        error = why is null ? null : Explain(why);
        Changed();
    }

    // When Tick next has something to draw (#7700): an arm's lapse, or "last seen" reading on.
    internal DateTimeOffset NextDue()
    {
        var seen = Words.NextChange(lastSeen, time.GetUtcNow());
        return armedAt is { } at && at.AddSeconds(ConfirmSeconds) < seen ? at.AddSeconds(ConfirmSeconds) : seen;
    }

    // When due: an arm lapses, and "last seen" moves on.
    internal void Tick()
    {
        if (armedAt is { } at && time.GetUtcNow() - at >= TimeSpan.FromSeconds(ConfirmSeconds))
        {
            armedAt = null;
            Changed();
        }
        Raise(nameof(LastSeenText));
        Raise(nameof(SeenText));
    }

    public static string Explain(string why) => why switch
    {
        "online" => "It is back online, so it was not forgotten.",
        "not-found" => "The relay no longer lists it.",
        "rate-limited" => "Too many machines forgotten just now. Try again in a minute.",
        "not-allowed" => "The relay refused: only a person's device can forget a machine.",
        "unsupported" or "disabled" => "The relay cannot forget machines yet.",
        "unavailable" => "The relay cannot reach its list of machines just now. Try again in a minute.",
        "unreachable" => "The relay did not answer. Try again when connected.",
        _ => $"The relay refused: {why}.",
    };

    void Changed()
    {
        Raise(nameof(Armed));
        Raise(nameof(Busy));
        Raise(nameof(CanForget));
        Raise(nameof(ForgetText));
        Raise(nameof(ForgetName));
        Raise(nameof(Error));
        Raise(nameof(HasError));
    }
}
