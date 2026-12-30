using System.Text.Json;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Files with a session.answer (#695 S1): claimed and staged exactly as a reply's, then named once,
// one "Attached: <path>" line each, after the person's words in the question's one free-text place.
// A resend under the same request types the same words again and claims nothing; other words, fields or files
// under the same request are refused.
sealed class AnswerFiles(AttachmentStore store)
{
    public const string Line = "Attached: ";
    public const string NoText = "files go only with a written answer, and this question has no one box to write in; send them with a reply";
    const int Remembered = 256;

    readonly object gate = new();
    // Each request's peer, session, question, words, fields and files, and the words it typed once they were typed. One sent
    // again while the first is still going waits for it, then types its words; one under the same request for anything else is refused.
    readonly Dictionary<string, (string Key, TaskCompletionSource<AnswerRequest?> Named)> sent = new(StringComparer.OrdinalIgnoreCase);
    readonly Queue<string> order = new();

    public async Task<AnswerResult> SendAsync(string peer, AnswerRequest request, Question? asked, Func<AnswerRequest, Task<AnswerResult>> answer)
    {
        if (request.Attachments is not { Count: > 0 } refs) { return await answer(request with { Attachments = null }); }
        if (Attachments.RefsProblem(refs, "answer") is { } bad) { return Refused(bad); }
        var fields = request.Fields is null ? "" : string.Join('\u001f', request.Fields.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => k.Key + "=" + k.Value.GetRawText()));
        var key = string.Join('\n', peer, request.Id, request.Question, request.Text ?? "", fields, string.Join(',', refs.Select(r => r.Id.ToLowerInvariant())));
        var mine = new TaskCompletionSource<AnswerRequest?>(TaskCreationOptions.RunContinuationsAsynchronously);
        (string Key, TaskCompletionSource<AnswerRequest?> Named) earlier;
        lock (gate) { if (!sent.TryGetValue(request.Request, out earlier)) { sent[request.Request] = (key, mine); } }
        if (earlier.Named is { } first)
        {
            if (earlier.Key != key) { return Refused("this request already went with other files or words; send a new request"); }
            return await first.Task is { } again ? await answer(again) : await SendAsync(peer, request, asked, answer);
        }
        AnswerRequest? named = null;
        try { return await FirstAsync(peer, request, asked, refs, answer, n => named = n); }
        finally
        {
            lock (gate)
            {
                if (named is not null) { order.Enqueue(request.Request); }
                else { sent.Remove(request.Request); }
                while (order.Count > Remembered) { sent.Remove(order.Dequeue()); }
            }
            mine.SetResult(named);
        }
    }

    async Task<AnswerResult> FirstAsync(string peer, AnswerRequest request, Question? asked, IReadOnlyList<AttachmentRef> refs,
        Func<AnswerRequest, Task<AnswerResult>> answer, Action<AnswerRequest> typedAs)
    {
        if (asked is null || asked.Id != request.Question) { return new AnswerResult(AnswerOutcome.Stale, "the session is no longer asking that question"); }
        var plain = request with { Attachments = null };
        if (Place(asked, plain) is not { } place) { return Refused(NoText); }
        if (!place.Words(plain, out var words)) { return Refused($"write something in \"{place.Label}\" to send files with it"); }
        // Checked as it will be typed, with the files' lines in it, so files alone answer a box that must not be empty.
        if (Answers.Check(asked, place.With(plain, Join(words, [Line]))) is { } problem) { return Refused(problem); }

        var (claim, claimProblem) = store.Claim(peer, refs);
        if (claim is null) { return Refused(claimProblem!); }
        var typed = false;
        try
        {
            IReadOnlyList<string> paths;
            // Not mentionable: each path is typed on its own line, never in an @ mention, so a spaced folder keeps its full name.
            try { paths = store.Stage(claim, mentionable: false); }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { return Refused($"the files could not be staged: {e.Message}"); }
            var named = place.With(plain, Join(words, paths.Select(p => Line + p)));
            if (Answers.Check(asked, named) is { } staged) { return Refused(staged); }
            var result = await answer(named);
            typed = result.Outcome is AnswerOutcome.Delivered or AnswerOutcome.Unconfirmed or AnswerOutcome.Queued;
            if (typed) { typedAs(named); }
            return result;
        }
        finally
        {
            if (typed) { store.Consume(claim); } else { store.Release(claim); }
        }
    }

    static string Join(string words, IEnumerable<string> lines) => string.Join('\n', words.Length == 0 ? lines : lines.Prepend(words));

    // The question an answer naming a whole one's digest (#1010) is checked against: the whole one when the digest is its, as
    // AnswerService.Whole takes it; null, refused, when the digest names another.
    public static Question? Whole(Question listed, Question? unbudgeted, string? digest)
    {
        if (digest is null) { return listed; }
        if (unbudgeted is not { Truncated: not true } whole || whole.Id != listed.Id || QuestionProtocol.Digest(whole) != digest) { return null; }
        return listed.Truncated == true ? whole with { AnswerAtMachine = listed.AnswerAtMachine } : listed;
    }
    static AnswerResult Refused(string reason) => new(AnswerOutcome.Refused, reason);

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
            words = Field is null ? r.Text ?? "" : "";
            if (Field is null || r.Fields?.TryGetValue(Field, out var v) != true) { return true; }
            if (v.ValueKind != JsonValueKind.String) { return false; }
            words = v.GetString()!;
            return true;
        }

        public AnswerRequest With(AnswerRequest r, string value) => Field is null
            ? r with { Text = value }
            : r with { Fields = new Dictionary<string, JsonElement>(r.Fields ?? new Dictionary<string, JsonElement>()) { [Field] = JsonSerializer.SerializeToElement(value, ProtocolJson.Options) } };
    }
}
