using System.Buffers;
using System.Text;
using System.Text.Json;
using AgentBridge.Inbox.Contract;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// Headless ask_user Q3, the keeper's side of keeper.question: each form its runtime opens (the adapter's "question" event, with the turn it is
// bound to) is reported to the host with the keeper's runtime epoch, so a person's answer can be addressed and fenced (KeeperQuestionOp).
// Kept until the form closes or resolves, and reported again over every connection the session is named on (ReportAllAsync, run by the
// naming KeeperLink reapplies on reconnect), so a host restart forgets nothing still open. A report that fails (the connection going, a
// form opened while a reconnect was naming) is tried again while the form is open; a refusal is logged and not retried. Nothing is reported
// on close to a host that did not say it takes closes (below): that host keeps the entry, and an answer that comes late is settled stale
// by this keeper's fence, never left waiting.
// What a form asks: a headless form is on no console, so a host can show it only if told what it asks (IQuestionSource). The host says when
// it takes that, with "questionContent": true on its keeper.session ack, and only the connection whose ack said so is sent `asked`, or
// a close ("closed": true, once the form is gone from the runtime); every
// other host is sent exactly the five members it always was. Told, never guessed from a refusal: a keeper and its host can be different
// versions during an update, and a retry without the content on bad-argument would hide a real validation fault on a new host behind a
// question nobody can read. What a form asks is read once, as it opens, and that same content is replayed to a later host (the adapter may
// have closed it since). One that cannot be said whole is reported without it, never cut to fit.
internal sealed class KeeperQuestionReports(Guid request, Func<string?> session, Guid epoch, Func<IClientChannel> current, Action<string> log, TimeProvider? time = null,
    IInboxAdapter? adapter = null)
{
    internal const int MaxNativeId = 256, MaxMessage = 8 * 1024, MaxInput = 16 * 1024, MaxFields = 8, MaxOptions = 16;
    // Escaping can make text within those caps several times larger as JSON, and a report over one message would never be sent at all.
    // Measured as the channel writes it (ProtocolJson): the channel escapes the text again its own way, whatever wrote it here.
    internal const int MaxAsked = ProtocolJson.MaxMessageBytes - 1024;
    // By: the connection whose host answered this form's open `recorded`. A host process is not known across connections, so nothing is
    // taken as recorded on any other: a close goes only to the connection that recorded the open.
    sealed class Form(string turn, JsonElement? asked)
    {
        public string Turn => turn;
        public JsonElement? Asked => asked;
        public IClientChannel? By;
    }

    internal TimeSpan Retry { get; init; } = TimeSpan.FromSeconds(1);
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly IQuestionSource? asks = adapter as IQuestionSource;
    readonly Lock gate = new();
    readonly Dictionary<Guid, Form> open = [];
    // The connection the session was last named on, when that naming's ack said the host takes content; otherwise null.
    IClientChannel? taking;
    CancellationToken life;

    // The keeper.session ack of a host that takes `asked` and closes. Only JSON true: a host before this never says it.
    internal static bool TakesContent(JsonElement ack) =>
        ack.ValueKind == JsonValueKind.Object && ack.TryGetProperty("questionContent", out var said) && said.ValueKind == JsonValueKind.True;

    public async Task RunAsync(IAsyncEnumerable<RuntimeEvent> events, CancellationToken ct)
    {
        life = ct;
        try
        {
            await foreach (var e in events.WithCancellation(ct))
            {
                if (e is { Kind: "question", QuestionId: { } q, TurnId: { Length: > 0 } turn })
                {
                    Form? said;
                    lock (gate) { said = open.GetValueOrDefault(q); }
                    // An event said twice reports again, as ever, and does not ask the adapter again.
                    var form = said is { } same && same.Turn == turn ? same : new Form(turn, Content(q));
                    lock (gate) { open[q] = form; }
                    _ = UntilAsync(() => Opened(q, form), () => ReportAsync(current(), q, form, ct), "", ct);
                }
                else if (e is { Kind: "question-closed" or "question-resolved", QuestionId: { } done }) { Closed(done); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (!ct.IsCancellationRequested) { log($"keeper: question reports stopped ({e.GetType().Name})"); }
    }

    // Every form still open, over a connection the session was just named on. A connection lost here is the naming's to handle (thrown).
    // content: that naming's ack (TakesContent), which says what this connection is sent until the session is named again. A close owed
    // to the connection before is dropped with it: this host may be another process that never had the open, and a form still open is
    // recorded again here before anything is closed on it.
    public async Task ReportAllAsync(IClientChannel over, CancellationToken ct, bool content = false)
    {
        KeyValuePair<Guid, Form>[] all;
        lock (gate)
        {
            taking = content ? over : null;
            all = [.. open];
        }
        foreach (var (q, form) in all) { await ReportAsync(over, q, form, ct); }
    }

    // A form gone from the runtime. Its close is owed only to the host that recorded its open; one whose open is still being tried is
    // forgotten (the trying stops), and if that open is answered `recorded` after all, ReportAsync sends the close then.
    void Closed(Guid question)
    {
        IClientChannel on;
        string turn;
        lock (gate)
        {
            if (!open.Remove(question, out var form) || taking is null || !ReferenceEquals(form.By, taking)) { return; }
            (on, turn) = (taking, form.Turn);
        }
        _ = CloseUntilAsync(on, question, turn);
    }

    // Tried while `on` is still the connection the session is named on. Answered, recorded or refused, it is not said again.
    Task CloseUntilAsync(IClientChannel on, Guid question, string turn) => UntilAsync(() => { lock (gate) { return ReferenceEquals(taking, on); } }, async () =>
    {
        if (session() is not { Length: > 0 } named) { return; }
        var (id, runtime) = (question.ToString("D"), epoch.ToString("D"));
        await SendAsync(on, new { request = request.ToString("D"), session = named, question = id, epoch = runtime, turn, closed = true }, "close", life);
    }, "'s close", life);

    async Task UntilAsync(Func<bool> wanted, Func<Task> send, string what, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && wanted())
            {
                try
                {
                    await send();
                    return;
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException or TimeoutException or InvalidOperationException && !ct.IsCancellationRequested)
                {
                    log($"keeper: a form{what} could not be reported to the host yet ({e.GetType().Name}); retrying");
                    await Task.Delay(Retry, clock, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) { log($"keeper: a form{what} was not reported to the host ({e.GetType().Name})"); }
    }

    bool Opened(Guid question, Form form) { lock (gate) { return open.TryGetValue(question, out var f) && ReferenceEquals(f, form); } }

    // Before the session is named there is no session to report it for; the naming reports it.
    async Task ReportAsync(IClientChannel over, Guid question, Form form, CancellationToken ct)
    {
        if (session() is not { Length: > 0 } named) { return; }
        JsonElement? asked;
        lock (gate) { asked = ReferenceEquals(over, taking) ? form.Asked : null; }
        var (id, runtime) = (question.ToString("D"), epoch.ToString("D"));
        object report = asked is { } content
            ? new { request = request.ToString("D"), session = named, question = id, epoch = runtime, turn = form.Turn, asked = content }
            : new { request = request.ToString("D"), session = named, question = id, epoch = runtime, turn = form.Turn };
        if (!await SendAsync(over, report, "report", ct)) { return; }
        bool gone;
        lock (gate)
        {
            // A connection the session has since been named away from keeps no claim on the close: the new one may have recorded it already.
            if (ReferenceEquals(over, taking)) { form.By = over; }
            // It closed while this report was on its way: the host has it now, so the close it was owed is sent after all (if this
            // connection is one that takes closes, which CloseUntilAsync asks before it sends).
            gone = !open.ContainsKey(question);
        }
        if (gone) { _ = CloseUntilAsync(over, question, form.Turn); }
    }

    // True only when the host answered `recorded`. A refusal, bad-argument too, is logged and not sent again, with or without the content.
    async Task<bool> SendAsync(IClientChannel over, object data, string what, CancellationToken ct)
    {
        try
        {
            var reply = await over.CallAsync(KeeperQuestionOp.Op, data, ct: ct);
            if (KeeperCommand.Refusal(reply, "recorded") is not { } refused) { return true; }
            log($"keeper: the host refused a form's {what} ({refused})");
        }
        catch (Exception refused) when (refused is LocalRefusedException or HostErrorException)
        { log($"keeper: the host refused a form's {what} ({refused.GetType().Name})"); }
        return false;
    }

    // What the form asks, as it is sent, or null with one line saying why not. The line names the form and the reason only: a message or an
    // approval's input (a command line, a file's contents) is never logged. An adapter that throws here loses the content, not the report.
    JsonElement? Content(Guid question)
    {
        if (asks is null) { return null; }
        string why;
        try
        {
            if (asks.Asked(question) is not { } asked) { why = "asked:none"; }
            else if ((asked.Invalid() ?? Over(asked)) is { } bad) { why = bad; }
            else if (Wire(asked) is var wire && ProtocolJson.ByteCount(wire) <= MaxAsked) { return wire; }
            else { why = "asked:over-one-message"; }
        }
        catch (Exception e) { why = $"asked:{e.GetType().Name}"; }
        log($"keeper: question {question:D} is reported without what it asks ({why})");
        return null;
    }

    // Message and input are measured as the UTF-8 they are sent as, not in characters.
    static string? Over(AskedQuestion asked) =>
        asked.NativeId.Length > MaxNativeId || asked.NativeId.Any(char.IsControl) ? "asked:native-id-not-256-printable"
        : Encoding.UTF8.GetByteCount(asked.Message) > MaxMessage ? "asked:message-over-8KiB"
        : asked.Input is { } input && Encoding.UTF8.GetByteCount(input) > MaxInput ? "asked:input-over-16KiB"
        : asked.Fields.Count > MaxFields ? "asked:over-8-fields"
        : asked.Fields.Any(f => f.Options.Count > MaxOptions) ? "asked:over-16-options"
        : !Enum.IsDefined(asked.Kind) || asked.Fields.Any(f => !Enum.IsDefined(f.Type)) ? "asked:unknown-kind-or-type" : null;

    static JsonElement Wire(AskedQuestion asked)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("nativeId", asked.NativeId);
            w.WriteString("kind", asked.Kind == AskedKind.Approval ? "approval" : "form");
            w.WriteString("message", asked.Message);
            w.WriteStartArray("fields");
            foreach (var f in asked.Fields)
            {
                w.WriteStartObject();
                w.WriteString("name", f.Name);
                if (f.Title is not null) { w.WriteString("title", f.Title); }
                if (f.Description is not null) { w.WriteString("description", f.Description); }
                w.WriteString("type", f.Type switch { AskedType.Multi => "multi", AskedType.Text => "text", _ => "choice" });
                w.WriteStartArray("options");
                foreach (var o in f.Options)
                {
                    w.WriteStartObject();
                    w.WriteString("value", o.Value);
                    if (o.Description is not null) { w.WriteString("description", o.Description); }
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteBoolean("allowOther", f.AllowOther);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            if (asked.Input is not null) { w.WriteString("input", asked.Input); }
            w.WriteEndObject();
        }
        return JsonSerializer.Deserialize<JsonElement>(buffer.WrittenSpan);
    }
}
