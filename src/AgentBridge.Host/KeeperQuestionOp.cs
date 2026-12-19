using System.Text;
using System.Text.Json;
using AgentBridge.Host.Core.Parsing;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Launch;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// Headless ask_user Q3: the keeper.question pipe op. A headless session's form (ACP elicitation/create, ask_user) waits on a person, and the
// person's answer is an inbox Answer, which is targeted (inbox-contract §2): it names the keeper's runtime epoch and the turn the form is bound
// to, neither of which the host can read from the session's events. So the keeper reports each form as it opens: the bridge question id
// (CopilotAcpAdapter.FormQuestionId, which the host derives too from the ask_user call it shows), its runtime epoch and turn. The host takes it
// only from the keeper registered for that request with that session named and inbox-owned, identified by the pipe as for keeper.session,
// and keeps it in memory (KeeperQuestions); a keeper reconnecting after a host restart reports its open forms again.
// R5 (P6b1): this host says it takes what a question asks (keeper.session's ack, "questionContent": true), so a report may carry one more
// member: `asked`, the question's content (FABLE-QUESTION-SEAM, the shape KeeperQuestionReports.Wire writes), held to the keeper's caps and
// to AskedQuestion.Invalid(), or `closed`: true, the question gone from the runtime. Content that is not exactly that is refused whole.
public sealed class KeeperQuestionOp(Func<HeadlessLaunch?> launch, KeeperQuestions questions, Func<IProtocolChannel, KeeperProcess?>? client = null)
{
    public const string Op = "keeper.question";
    // Longer than any turn id the adapter makes.
    internal const int MaxTurn = 128;

    readonly Func<IProtocolChannel, KeeperProcess?> client = client ?? KeeperRegisterOp.PipeClient;

    public object Handle(IProtocolChannel channel, JsonElement data)
    {
        if (launch() is not { } headless) { return Refused("unavailable", "headless launch is not available on this host"); }
        var members = data.ValueKind == JsonValueKind.Object ? data.EnumerateObject().Count() : 0;
        AskedQuestion? asked = null;
        var closed = false;
        if (members == 6 && data.TryGetProperty("asked", out var content)) { asked = Content(content); }
        else if (members == 6 && data.TryGetProperty("closed", out var flag) && flag.ValueKind == JsonValueKind.True) { closed = true; }
        if ((members != 5 && asked is null && !closed)
            || Id(data, "request") is not { } request || Text(data, "session") is not { Length: > 0 } session
            || Id(data, "question") is not { } question || Id(data, "epoch") is not { } epoch
            || Text(data, "turn") is not { Length: > 0 and <= MaxTurn } turn)
        {
            return Refused("bad-argument", "keeper.question takes exactly a request, a session, a question, an epoch and a turn, and either what it asks or closed");
        }
        if (client(channel) is not { } keeper) { return Refused(KeeperRegistration.NotSpawned, "the keeper process could not be read"); }
        if (!headless.Keeps(request, keeper.Identity, session)) { return Refused("wrong-keeper", "this keeper does not keep that session"); }
        if (closed) { questions.Close(session, question, epoch, turn); }
        else { questions.Open(session, question, epoch, turn, asked, channel); }
        return new { result = "recorded" };
    }

    // The `asked` member, exactly as the keeper writes it, or null for anything else (a member unknown, null or of another kind, a cap passed).
    static AskedQuestion? Content(JsonElement a)
    {
        if (a.ValueKind != JsonValueKind.Object || !Only(a, "nativeId", "kind", "message", "fields", "input")
            || Text(a, "nativeId") is not { Length: > 0 and <= KeeperQuestionReports.MaxNativeId } nativeId || nativeId.Any(char.IsControl)
            || Text(a, "kind") switch { "form" => AskedKind.Form, "approval" => AskedKind.Approval, _ => (AskedKind?)null } is not { } kind
            || Text(a, "message") is not { } message || Encoding.UTF8.GetByteCount(message) > KeeperQuestionReports.MaxMessage
            || !a.TryGetProperty("fields", out var list) || list.ValueKind != JsonValueKind.Array
            || list.GetArrayLength() is 0 or > KeeperQuestionReports.MaxFields)
        {
            return null;
        }
        string? input = null;
        if (a.TryGetProperty("input", out _) && (Text(a, "input") is not { } said || Encoding.UTF8.GetByteCount(input = said) > KeeperQuestionReports.MaxInput)) { return null; }
        var fields = new List<AskedField>();
        foreach (var f in list.EnumerateArray())
        {
            if (f.ValueKind != JsonValueKind.Object || !Only(f, "name", "title", "description", "type", "options", "allowOther")
                || Text(f, "name") is not { Length: > 0 } name || !Optional(f, "title", out var title) || !Optional(f, "description", out var description)
                || Text(f, "type") switch { "choice" => AskedType.Choice, "multi" => AskedType.Multi, "text" => AskedType.Text, _ => (AskedType?)null } is not { } type
                || !f.TryGetProperty("allowOther", out var other) || other.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !f.TryGetProperty("options", out var offered) || offered.ValueKind != JsonValueKind.Array
                || offered.GetArrayLength() > KeeperQuestionReports.MaxOptions || (type == AskedType.Text && offered.GetArrayLength() > 0))
            {
                return null;
            }
            var options = new List<AskedOption>();
            foreach (var o in offered.EnumerateArray())
            {
                if (o.ValueKind != JsonValueKind.Object || !Only(o, "value", "description") || Text(o, "value") is not { Length: > 0 } value
                    || !Optional(o, "description", out var about))
                {
                    return null;
                }
                options.Add(new(value, about));
            }
            fields.Add(new(name, title, description, type, options, other.GetBoolean()));
        }
        var asked = new AskedQuestion(nativeId, kind, message, fields, input);
        return asked.Invalid() is null ? asked : null;
    }

    static bool Only(JsonElement o, params string[] names) => o.EnumerateObject().All(m => names.Contains(m.Name, StringComparer.Ordinal));

    // Absent, or a string: never null, which the keeper does not write.
    static bool Optional(JsonElement o, string name, out string? value)
    {
        value = Text(o, name);
        return value is not null || !o.TryGetProperty(name, out _);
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
// R5 (P6b2): what a headless Claude session shows it asks is what its keeper said (Showing): no transcript holds a pending permission ask.
public sealed class KeeperQuestions(Func<DateTimeOffset>? now = null)
{
    public const int Capacity = 1024;
    // Content: what it asks, when its keeper said (R5); null once it closes, or when not said. Closed: its keeper said it closed.
    // Shown: Content as a session shows it, built once; Via: the connection it was said on, and shown only while that is open (a keeper lost).
    public sealed record Asked(Guid Epoch, string Turn, AskedQuestion? Content = null, bool Closed = false)
    {
        public Question? Shown { get; init; }
        public IProtocolChannel? Via { get; init; }
    }

    readonly Func<DateTimeOffset> now = now ?? (() => DateTimeOffset.UtcNow);
    readonly Lock gate = new();
    readonly Dictionary<(string Session, Guid Question), Asked> open = [];
    readonly Queue<(string Session, Guid Question)> order = new();

    // A session whose shown question may have changed: one opened or closed, or the connection one was said on gone.
    public event Action<string>? Changed;

    public void Open(string session, Guid question, Guid epoch, string turn, AskedQuestion? content = null, IProtocolChannel? via = null)
    {
        lock (gate)
        {
            if (!open.ContainsKey((session, question))) { order.Enqueue((session, question)); }
            // Reported again (a reconnect), it was asked when it was first.
            var at = open.GetValueOrDefault((session, question)) is { Closed: false, Shown: { } was } ? was.AskedAt : now();
            open[(session, question)] = new(epoch, turn, content) { Shown = content is null ? null : Shown(question, content, at), Via = via };
            while (open.Count > Capacity && order.TryDequeue(out var oldest)) { open.Remove(oldest); }
        }
        via?.Closed.ContinueWith(_ => Changed?.Invoke(session), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        Changed?.Invoke(session);
    }

    // The question a session shows: the first still open of those its keeper said the content of, on a connection still open, saying how many wait.
    public Question? Showing(string session)
    {
        lock (gate)
        {
            var shown = order.Where(k => k.Session == session).Select(k => open.GetValueOrDefault(k))
                .Where(a => a is { Closed: false, Shown: not null } && a.Via?.IsOpen != false).Select(a => a!.Shown!).ToList();
            return shown.Count switch { 0 => null, 1 => shown[0], _ => shown[0] with { Waiting = shown.Count } };
        }
    }

    // An approval keeps the host's own decision (approve once or deny, InboxReplies says Allow or Deny to the keeper) and carries the call as
    // Input, so the input gate and every client treat it as any other; a form's fields are the keeper's, in its order.
    internal static Question Shown(Guid id, AskedQuestion asked, DateTimeOffset at)
    {
        if (asked.Kind == AskedKind.Approval) { return QuestionMapper.Approval(id.ToString("D"), asked.Message, at) with { Input = asked.Input }; }
        var fields = asked.Fields.Select(f => new Field
        {
            Name = f.Name,
            Title = f.Title,
            Description = Described(f),
            Type = f.Type switch { AskedType.Multi => FieldType.Multi, AskedType.Text => FieldType.Text, _ => FieldType.Choice },
            Options = f.Type == AskedType.Text ? null : [.. f.Options.Select(o => new Option(o.Value))],
            AllowOther = f.AllowOther ? true : null,
            Required = true,
        }).ToList();
        var message = Limits.KeepStart(asked.Message, Limits.QuestionMessage)!;
        return new Question
        {
            Id = id.ToString("D"), Kind = QuestionKind.Form, Message = message, Truncated = message.Length < asked.Message.Length ? true : null,
            Fields = fields, AskedAt = at,
        };
    }

    // An option's description has nowhere of its own on a Field: it is listed under the field's.
    static string? Described(AskedField f)
    {
        var about = f.Options.Where(o => o.Description is { Length: > 0 }).Select(o => $"- **{o.Value}**: {o.Description}").ToList();
        return about.Count == 0 ? f.Description : string.Join("\n", f.Description is { Length: > 0 } d ? [d, "", .. about] : about);
    }

    public Asked? Find(string session, Guid question) { lock (gate) { return open.GetValueOrDefault((session, question)); } }

    // Its content goes, so nothing shows it, but the entry stays, as for a host that never hears a close: an answer admitted as it closed
    // is still settled stale by its keeper. Only the close of the open as reported (epoch and turn): a replaced one is not closed by it.
    public void Close(string session, Guid question, Guid epoch, string turn)
    {
        lock (gate)
        {
            if (open.GetValueOrDefault((session, question)) is not { } asked || asked.Epoch != epoch || asked.Turn != turn) { return; }
            open[(session, question)] = asked with { Content = null, Closed = true, Shown = null };
        }
        Changed?.Invoke(session);
    }
}
