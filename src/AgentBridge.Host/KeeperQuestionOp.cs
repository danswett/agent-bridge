using System.Text.Json;
using AgentBridge.Inbox.Launch;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// Headless ask_user Q3: the keeper.question pipe op. A headless session's form (ACP elicitation/create, ask_user) waits on a person, and the
// person's answer is an inbox Answer, which is targeted (inbox-contract §2): it names the keeper's runtime epoch and the turn the form is bound
// to, neither of which the host can read from the session's events. So the keeper reports each form as it opens: the bridge question id
// (CopilotAcpAdapter.FormQuestionId, which the host derives too from the ask_user call it shows), its runtime epoch and turn. The host takes it
// only from the keeper registered for that request with that session named and inbox-owned, identified by the pipe as for keeper.session,
// and keeps it in memory (KeeperQuestions); a keeper reconnecting after a host restart reports its open forms again.
public sealed class KeeperQuestionOp(Func<HeadlessLaunch?> launch, KeeperQuestions questions, Func<IProtocolChannel, KeeperProcess?>? client = null)
{
    public const string Op = "keeper.question";
    // Longer than any turn id the adapter makes.
    internal const int MaxTurn = 128;
    // L2: the second shape, {request, session, epoch, state: "refused", reason}, for a form the keeper's runtime cancelled; the reason is one of
    // the adapter's fixed few, so no form content ever reaches the host.
    public const string RefusedState = "refused";
    public static readonly IReadOnlySet<string> RefusedReasons = new HashSet<string>(StringComparer.Ordinal)
    { "mode", "forms-off", "no-session", "other-session", "duplicate", "cancelling", "capacity", "no-turn", "no-tool-call", "unreadable" };

    readonly Func<IProtocolChannel, KeeperProcess?> client = client ?? KeeperRegisterOp.PipeClient;

    public object Handle(IProtocolChannel channel, JsonElement data)
    {
        if (launch() is not { } headless) { return Refused("unavailable", "headless launch is not available on this host"); }
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("state", out _)) { return HandleRefused(channel, headless, data); }
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Count() != 5
            || Id(data, "request") is not { } request || Text(data, "session") is not { Length: > 0 } session
            || Id(data, "question") is not { } question || Id(data, "epoch") is not { } epoch
            || Text(data, "turn") is not { Length: > 0 and <= MaxTurn } turn)
        {
            return Refused("bad-argument", "keeper.question takes exactly a request, a session, a question, an epoch and a turn");
        }
        if (client(channel) is not { } keeper) { return Refused(KeeperRegistration.NotSpawned, "the keeper process could not be read"); }
        if (!headless.Keeps(request, keeper.Identity, session)) { return Refused("wrong-keeper", "this keeper does not keep that session"); }
        questions.Open(session, question, epoch, turn);
        return new { result = "recorded" };
    }

    object HandleRefused(IProtocolChannel channel, HeadlessLaunch headless, JsonElement data)
    {
        if (data.EnumerateObject().Count() != 5 || Id(data, "request") is not { } request || Text(data, "session") is not { Length: > 0 } session
            || Id(data, "epoch") is null || Text(data, "state") != RefusedState || Text(data, "reason") is not { } reason || !RefusedReasons.Contains(reason))
        {
            return Refused("bad-argument", "a refused keeper.question takes exactly a request, a session, an epoch, state refused and a known reason");
        }
        if (client(channel) is not { } keeper) { return Refused(KeeperRegistration.NotSpawned, "the keeper process could not be read"); }
        if (!headless.Keeps(request, keeper.Identity, session)) { return Refused("wrong-keeper", "this keeper does not keep that session"); }
        questions.Refuse(session, reason, DateTimeOffset.UtcNow);
        return new { result = "recorded" };
    }

    static Guid? Id(JsonElement data, string name) =>
        Text(data, name) is { } text && Guid.TryParseExact(text, "D", out var id) && id != Guid.Empty ? id : null;

    static string? Text(JsonElement data, string name) =>
        data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static object Refused(string reason, string message) => new { result = "refused", reason, message };
}

// The forms headless sessions' keepers reported open, by session and bridge question id, in memory only: a host restart forgets them until each
// keeper reconnects and reports again. An entry is kept past its form's close (the host never hears one close), so an answer the host admits
// as its form closes on the runtime (HostInboxDelivery.AnswerAsync) is still appended and its keeper settles it stale (stale:question); the
// oldest go past Capacity. A form reported again (a reconnect, a new keeper's epoch) is replaced.
public sealed class KeeperQuestions
{
    public const int Capacity = 1024;
    public sealed record Asked(Guid Epoch, string Turn);

    readonly Lock gate = new();
    readonly Dictionary<(string Session, Guid Question), Asked> open = [];
    readonly Queue<(string Session, Guid Question)> order = new();

    public void Open(string session, Guid question, Guid epoch, string turn)
    {
        lock (gate)
        {
            if (!open.ContainsKey((session, question))) { order.Enqueue((session, question)); }
            open[(session, question)] = new(epoch, turn);
            while (open.Count > Capacity && order.TryDequeue(out var oldest)) { open.Remove(oldest); }
        }
    }

    public Asked? Find(string session, Guid question) { lock (gate) { return open.GetValueOrDefault((session, question)); } }

    // L2: the latest form each session's keeper reported cancelled, its reason and time only; bounded like the open forms.
    public sealed record Cancelled(string Reason, DateTimeOffset At);
    readonly Dictionary<string, Cancelled> cancelled = [];
    readonly Queue<string> cancelledOrder = new();

    // Told, outside the gate, which session's cancelled form changed, so its card shows it at once.
    public Action<string>? RefusedChanged { get; set; }

    public void Refuse(string session, string reason, DateTimeOffset at)
    {
        lock (gate)
        {
            if (!cancelled.ContainsKey(session)) { cancelledOrder.Enqueue(session); }
            cancelled[session] = new(reason, at);
            while (cancelled.Count > Capacity && cancelledOrder.TryDequeue(out var oldest)) { cancelled.Remove(oldest); }
        }
        RefusedChanged?.Invoke(session);
    }

    public Cancelled? Refused(string session) { lock (gate) { return cancelled.GetValueOrDefault(session); } }
}
