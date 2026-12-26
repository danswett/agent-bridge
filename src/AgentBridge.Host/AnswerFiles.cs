using System.Text.Json;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Files with a session.answer (#695 S1): claimed and staged exactly as a reply's, then named once,
// one "Attached: <path>" line each, after the person's words in the question's one free-text place.
// A resend under the same request types the same words again and claims nothing.
sealed class AnswerFiles(AttachmentStore store)
{
    public const string Line = "Attached: ";
    public const string NoText = "files go only with a written answer, and this question has no one box to write in; send them with a reply";
    const int Remembered = 256;

    readonly object gate = new();
    readonly Dictionary<string, (string Refs, AnswerRequest Named)> sent = new(StringComparer.OrdinalIgnoreCase);
    readonly Queue<string> order = new();

    public async Task<AnswerResult> SendAsync(string peer, AnswerRequest request, Question? asked, Func<AnswerRequest, Task<AnswerResult>> answer)
    {
        if (request.Attachments is not { Count: > 0 } refs) { return await answer(request with { Attachments = null }); }
        if (Attachments.RefsProblem(refs, "answer") is { } bad) { return Refused(bad); }
        var key = string.Join(',', refs.Select(r => r.Id.ToLowerInvariant()));
        (string Refs, AnswerRequest Named) earlier;
        bool resend;
        lock (gate) { resend = sent.TryGetValue(request.Request, out earlier); }
        if (resend)
        {
            return earlier.Refs == key ? await answer(earlier.Named) : Refused("this request already went with other files; send a new request");
        }
        if (asked is null || asked.Id != request.Question) { return new AnswerResult(AnswerOutcome.Stale, "the session is no longer asking that question"); }
        var plain = request with { Attachments = null };
        if (Place(asked, plain) is not { } place) { return Refused(NoText); }
        if (Answers.Check(asked, plain) is { } problem) { return Refused(problem); }
        if (!place.Words(plain, out var words)) { return Refused($"write something in \"{place.Label}\" to send files with it"); }

        var (claim, claimProblem) = store.Claim(peer, refs);
        if (claim is null) { return Refused(claimProblem!); }
        var typed = false;
        try
        {
            IReadOnlyList<string> paths;
            try { paths = store.Stage(claim); }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { return Refused($"the files could not be staged: {e.Message}"); }
            var named = place.With(plain, words + string.Concat(paths.Select(p => "\n" + Line + p)));
            var result = await answer(named);
            typed = result.Outcome is AnswerOutcome.Delivered or AnswerOutcome.Unconfirmed;
            if (typed) { Remember(request.Request, key, named); }
            return result;
        }
        finally
        {
            if (typed) { store.Consume(claim); } else { store.Release(claim); }
        }
    }


    void Remember(string request, string refs, AnswerRequest named)
    {
        lock (gate)
        {
            if (sent.TryAdd(request, (refs, named))) { order.Enqueue(request); }
            while (order.Count > Remembered) { sent.Remove(order.Dequeue()); }
        }
    }

    static AnswerResult Refused(string reason) => new(AnswerOutcome.Refused, reason);

    public static Question? Whole(Question listed, Question? unbudgeted, string? digest) => listed;

    // Where the person's words go: a text question's answer, or a form's only text box.
    static Spot? Place(Question asked, AnswerRequest request)
    {
        if (asked.Kind != QuestionKind.Form) { return null; }
        if (asked.Fields.Count == 0) { return new Spot(null, "the answer"); }
        var boxes = asked.Fields.Where(f => f.Type == FieldType.Text).ToList();
        return boxes.Count == 1 ? new Spot(boxes[0].Name, boxes[0].Title ?? boxes[0].Name) : null;
    }

    sealed record Spot(string? Field, string Label)
    {
        public bool Words(AnswerRequest r, out string words)
        {
            if (Field is null) { words = r.Text ?? ""; return r.Text is not null; }
            words = "";
            if (r.Fields?.TryGetValue(Field, out var v) != true || v.ValueKind != JsonValueKind.String) { return false; }
            words = v.GetString()!;
            return true;
        }

        public AnswerRequest With(AnswerRequest r, string value) => Field is null
            ? r with { Text = value }
            : r with { Fields = new Dictionary<string, JsonElement>(r.Fields!) { [Field] = JsonSerializer.SerializeToElement(value, ProtocolJson.Options) } };
    }
}
