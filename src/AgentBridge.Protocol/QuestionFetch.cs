using System.Security.Cryptography;

// Bridge Protocol v1, session.question: the whole question a session is asking, when the session
// as listed (SessionBudget.Fit) cut it to fit and marked it truncated (#1010; docs/protocol/v1-sessions.md,
// "The whole question"). A person's devices only; sent only to a host that offers the capability.
namespace AgentBridge.Protocol;

public static class QuestionProtocol
{
    public const string Op = "session.question";
    public const string Capability = "sessions.question";
    // The reply, as JSON, stays this far under MaxMessageBytes, with room for the envelope.
    public const int MaxBytes = ProtocolJson.MaxMessageBytes - 1024;
    // The session has gone, or is no longer asking that question.
    public const string NotAsking = "not-asking";
    // The machine itself gave the host only part of it: there is no more to fetch.
    public const string Cut = "cut";
    // Whole, it is larger than one message: Bytes says how large, MaxBytes the most one can carry.
    public const string TooLarge = "too-large";
    public const int MaxQuestionId = 256;

    // Null when the host takes the request; otherwise why not.
    public static string? Check(QuestionRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.Id)) { return "session.question needs a session id"; }
        // UTF-8 bytes, as documented, not UTF-16 characters.
        if (System.Text.Encoding.UTF8.GetByteCount(r.Id) > HistoryLimits.MaxIdBytes) { return $"a session id is at most {HistoryLimits.MaxIdBytes} bytes"; }
        if (string.IsNullOrWhiteSpace(r.Question) || System.Text.Encoding.UTF8.GetByteCount(r.Question) > MaxQuestionId)
        { return $"session.question needs a question id of at most {MaxQuestionId} bytes"; }
        return null;
    }

    // What an answer names (AnswerRequest.Whole) to be checked against this whole question rather
    // than the cut one listed: a digest of everything in it but whether it is answered at the
    // machine, which the host decides again when the answer arrives. Worked out by the host only.
    public static string Digest(Question q) =>
        Convert.ToHexStringLower(SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(q with { AnswerAtMachine = null }, ProtocolJson.Options)));
}

public sealed record QuestionRequest
{
    public required string Id { get; init; }
    public required string Question { get; init; }
}

// Either Outcome (not-asking, cut or too-large; Bytes and MaxBytes with too-large), or the whole
// Question with its Digest, which an answer to it names as AnswerRequest.Whole.
public sealed record QuestionResult
{
    public string? Outcome { get; init; }
    public Question? Question { get; init; }
    public string? Digest { get; init; }
    public int? Bytes { get; init; }
    public int? MaxBytes { get; init; }
}