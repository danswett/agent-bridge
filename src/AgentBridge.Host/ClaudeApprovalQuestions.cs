using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Host.Core.Parsing;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// #1003 C1 (docs/design/claude-approval-channel.md): the Claude permission prompts the broker holds, listed as approval questions. Each registration gets
// a new id that maps, in memory, to the session, the request and the digest of the exact text listed (the message is that text), so an answer to an
// older text, or to a registration since replaced, is Unknown. sessions.answer for such an id resolves the broker as "person:" + the device id of a relay channel RemoteAuthorization calls a person; any other channel's answer is
// the broker's Principal refusal. Nothing types a key. Built only through ForHost, when permissions.claudeApproval is on (Windows).
public sealed class ClaudeApprovalQuestions
{
    public const string IdPrefix = "claude-approval:";
    sealed record Held(string Session, string Request, string Digest, Question Question, Task Verdict);

    readonly ClaudeApprovalBroker broker;
    readonly TimeProvider time;
    readonly string escapedApprove;
    readonly Lock gate = new();
    readonly Dictionary<string, Held> held = new(StringComparer.Ordinal);

    internal ClaudeApprovalQuestions(ClaudeApprovalBroker broker, TimeProvider? time = null, string escapedApprove = EscapedApproval.Confirm)
    {
        this.broker = broker;
        this.time = time ?? TimeProvider.System;
        this.escapedApprove = escapedApprove;
    }

    // Off (null) unless permissions.claudeApproval is on, never on a read-only host, and only on Windows. An escaped prompt follows permissions.escapedApproval (#803).
    internal static ClaudeApprovalQuestions? ForHost(HostSettings settings, bool windows) => settings.ClaudeApproval && !settings.ReadOnly && windows ? new(new ClaudeApprovalBroker(), escapedApprove: settings.EscapedApproval) : null;

    // Told the session whose listing changed (a prompt held, or settled), so its card is sent again.
    public Action<string>? Changed { get; set; }

    // As ClaudeApprovalBroker.Register; the prompt is listed while it waits. shown is the exact text listed, with the marks of what was escaped in it.
    internal Task<string?>? Register(string session, string request, string shown, IReadOnlyList<(int Start, int Length)> marks)
    {
        var verdict = broker.Register(session, request, shown);
        if (verdict is null) { return null; }
        var id = IdPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var question = QuestionMapper.Approval(id, shown, time.GetUtcNow(), approve: escapedApprove, marks: marks);
        // Only a text listed whole can be answered (the broker refuses more than PreviewMax as Truncated): one cut is left to the machine.
        if (question.Message != shown || question.Truncated == true) { return verdict; }
        lock (gate) { held[id] = new(session, request, ClaudeApprovalBroker.Digest(shown), question, verdict); }
        _ = verdict.ContinueWith(_ =>
        {
            lock (gate) { held.Remove(id); }
            Changed?.Invoke(session);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        Changed?.Invoke(session);
        return verdict;
    }

    // Ends the session's waits with no verdict (its hook went away), so none is left listed.
    internal void Withdraw(string session) => broker.Withdraw(session);

    // The prompt a session lists: the first of those it has waiting, or null.
    public Question? For(string session)
    {
        lock (gate)
        {
            return held.Values.Where(h => !h.Verdict.IsCompleted && string.Equals(h.Session, session, StringComparison.OrdinalIgnoreCase))
                .OrderBy(h => h.Question.AskedAt).Select(h => h.Question).FirstOrDefault();
        }
    }

    // sessions.answer for a prompt listed here, or null for any other question. principal is "person:" + the relay device's id for an answer that came
    // through the relay; anything else is refused by the broker and the prompt keeps waiting. confirmed is #803's, as the relay path checks it.
    internal AnswerResult? Answer(string principal, AnswerRequest request, IEscapedConfirmation? confirmed)
    {
        if (!request.Question.StartsWith(IdPrefix, StringComparison.Ordinal)) { return null; }
        // As AnswerService checks before anything else: a request that is not a UUID settles nothing, and the prompt keeps waiting.
        if (!Guid.TryParseExact(request.Request, "D", out _)) { return new(AnswerOutcome.Refused, "request must be a UUID"); }
        Held? prompt;
        lock (gate) { held.TryGetValue(request.Question, out prompt); }
        if (prompt is null || prompt.Verdict.IsCompleted || !string.Equals(prompt.Session, request.Id, StringComparison.OrdinalIgnoreCase))
        {
            return new(AnswerOutcome.Stale, "the session is no longer asking that question");
        }
        if (Answers.Check(prompt.Question, request) is { } invalid) { return new(AnswerOutcome.Refused, invalid); }
        if (Decision(request) is not { } approve) { return new(AnswerOutcome.Refused, "an approval is answered with decision approve or deny"); }
        if (approve && AnswerService.EscapedRefusal(prompt.Question, request, confirmed) is { } unconfirmed) { return new(AnswerOutcome.Refused, unconfirmed); }
        return broker.Resolve(principal, prompt.Session, prompt.Request, prompt.Digest, approve ? "allow" : "deny", prompt.Verdict) switch
        {
            ClaudeApprovalBroker.Result.Accepted => new(AnswerOutcome.Delivered),
            ClaudeApprovalBroker.Result.Principal => new(AnswerOutcome.Refused, AnswerService.AnswerRequiresPerson),
            ClaudeApprovalBroker.Result.Truncated => new(AnswerOutcome.Refused, "part of this approval didn't fit in the message from the machine, so it can only be answered at the machine"),
            ClaudeApprovalBroker.Result.Verdict => new(AnswerOutcome.Refused, "an approval is answered with decision approve or deny"),
            _ => new(AnswerOutcome.Stale, "the session is no longer asking that question"),
        };
    }

    // The principal of an answer on this channel: a person's device only through the relay, and only when RemoteAuthorization classed it a person
    // (a person pin, or with pins off a device the relay lists under a person kind). Any other relay peer, such as a host, is no person (Q12).
    internal static string PrincipalOf(IProtocolChannel channel, bool person) => channel is SecureChannel relay ? person ? $"person:{relay.PeerId}" : "peer:not-person" : "person:local";

    static bool? Decision(AnswerRequest request) =>
        request.Fields is { } fields && fields.TryGetValue("decision", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() switch { "approve" => true, "deny" => false, _ => null }
            : null;
}
