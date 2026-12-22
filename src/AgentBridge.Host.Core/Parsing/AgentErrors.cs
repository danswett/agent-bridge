using System.Globalization;
using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Core.Parsing;

// session.attention from an agent's own error records (#800). Read from their structured fields,
// never their wording: the words are the agent's to change, and a phrase that stopped matching
// would leave a signed-out session reading idle again, which is the bug #800 is. An agent gets a
// detector only once a real, redacted sample of its records has been captured.
//
// Claude Code: its own API-error entries (#867, AgentErrors.Claude). Codex: TODO(#800). No sample
// of its sign-in failure or turn-ending error was seen (#800, 2026-11-04), so none is guessed.
// Whether a Copilot session.error (the main agent's) ends its turn: every one but a model
// call's, retried within the turn, and a hook's (cli-main.js 1.0.105). The parser ends the turn
// and its questions on it (SessionState.FailTurn); the answer path's watch of what is waiting
// does the same on the same records (CopilotPermissionWatch).
public static class CopilotTurnErrors
{
    public static bool EndsTurn(JsonElement data) => Json.Str(data, "errorType") is not ("model_call" or "hook");

    // #1846: eligibility only, not permission to type. Only the recorded empty-response
    // signature (#1843) is known transient; a new cause needs a captured sample first.
    // Structured failures/remediation win even if their message matches that signature.
    public static bool CanRetry(JsonElement data)
    {
        if (!UniqueFields(data) || Json.Str(data, "errorType") != "query"
            || Json.Str(data, "message") != "No response was returned. Send your message again to retry.") { return false; }
        foreach (var field in data.EnumerateObject())
        {
            if (field.Name is "errorType" or "message") { continue; }
            if (field.Value.ValueKind != JsonValueKind.Null
                || field.Name is not ("statusCode" or "remediation" or "code" or "status" or "error" or "retryable" or "retryAfter")) { return false; }
        }
        return true;
    }

    static bool UniqueFields(JsonElement value)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        return value.ValueKind == JsonValueKind.Object && value.EnumerateObject().All(field => names.Add(field.Name));
    }

    public static AgentFailure Classify(JsonElement data)
    {
        var status = Json.Int(data, "statusCode");
        var cause = Json.Str(data, "errorType") == "authorization" || status is 401 or 403 || Json.Str(data, "remediation") == "sign_in"
            ? AgentFailureCause.Auth : status == 402 ? AgentFailureCause.Quota
            : AgentErrors.IsHostWedge(data) ? AgentFailureCause.HostWedge
            : CanRetry(data) ? AgentFailureCause.EmptyResponse : AgentFailureCause.Unknown;
        return new(cause);
    }

    public static SessionFailure? Observe(JsonElement record)
    {
        var data = Json.Obj(record, "data") ?? default;
        if (Json.Str(record, "type") != "session.error" || Json.Get(record, "agentId") is not null || !EndsTurn(data)) { return null; }
        if (!UniqueFields(record)) { return new(null, null, new(AgentFailureCause.Unknown)); }
        var id = Guid.TryParseExact(Json.Str(record, "id"), "D", out var parsed) ? (Guid?)parsed : null;
        var timestamp = Json.Str(record, "timestamp");
        var at = timestamp is { Length: >= 20 }
            && (timestamp[19] != '.' || timestamp.Length > 20 && char.IsAsciiDigit(timestamp[20]))
            && DateTimeOffset.TryParseExact(timestamp,
            ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
                "yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"],
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)
            ? (DateTimeOffset?)time : null;
        return new(id, at, Classify(data));
    }
}

internal static class AgentErrors
{
    // Copilot CLI's session.error. Three sign-in failures (#800, 2026-11-04 15:06, 16:29
    // and 16:45 PT) read { errorType: "authorization", statusCode: 401, remediation: "sign_in" };
    // any one of the three is taken as sign-in, so a CLI that drops one still reads. The CLI
    // ends the turn on every session.error but a model call's (retried within the turn) and a
    // hook's (cli-main.js 1.0.105), and those are null here: they end nothing.
    public static Attention? Copilot(JsonElement data, DateTimeOffset at)
    {
        if (!CopilotTurnErrors.EndsTurn(data)) { return null; }
        var type = Json.Str(data, "errorType");
        var status = Json.Int(data, "statusCode");
        var attention = new Attention
        {
            Kind = AttentionKind.Error, Since = at, Agent = AgentKind.Copilot,
            Failure = CopilotTurnErrors.Classify(data),
            ErrorType = type switch
            {
                "query" => AgentErrorType.Query, "execution" => AgentErrorType.Execution,
                "authorization" => AgentErrorType.Authorization, "session" => AgentErrorType.Session,
                _ => AgentErrorType.Other,
            },
        };
        if (Json.Str(data, "remediation") == "sign_in" || type == "authorization" || status == 401)
        {
            return attention with { Kind = AttentionKind.SignInNeeded, Provider = "github", Message = Template(AttentionKind.SignInNeeded, null, status, AgentKind.Copilot) };
        }
        var errorClass = status switch { 403 => ErrorClass.Auth, 429 => ErrorClass.Rate, _ => ErrorClass.Other };
        // #687: the CLI's own session host stopped acknowledging events (errorType "query", then
        // "execution" on every later session.send, 1.0.105 and later; seen again 2026-11-09 on
        // several sessions). It is the CLI's fault and never recovers until the session is
        // resumed, and a background agent finishing meanwhile can lose its result. The error has
        // no structured field to tell it from any other, so only the classification reads its
        // words; the notice shown is ours, so a session that can't be written to no longer reads
        // as a generic "stopped with an error".
        if (IsHostWedge(data))
        {
            return attention with { Message = HostWedgeMessage, ErrorClass = ErrorClass.Other };
        }
        return attention with
        {
            Message = CopilotTurnErrors.CanRetry(data) ? EmptyResponseMessage : Template(AttentionKind.Error, errorClass, status, AgentKind.Copilot),
            ErrorClass = errorClass,
        };
    }

    // Claude Code's own API error (#867): an assistant entry it writes itself (message.model
    // "<synthetic>"), marked isApiErrorMessage, with the Agent SDK's error code and the HTTP status
    // (2.1.178, anthropics/claude-code#68816). Read from those fields alone: its text quotes the
    // API's reply. An entry not so marked ("No response requested.") is no error.
    public static Attention? Claude(JsonElement entry, DateTimeOffset at)
    {
        if (Json.Str(entry, "type") != "assistant" || Json.Bool(entry, "isApiErrorMessage") != true) { return null; }
        var error = Json.Str(entry, "error");
        var status = Json.Int(entry, "apiErrorStatus");
        var attention = new Attention { Kind = AttentionKind.Error, Since = at, Agent = AgentKind.Claude };
        if (error == "authentication_failed" || status == 401)
        {
            return attention with
            {
                Kind = AttentionKind.SignInNeeded, Provider = "anthropic", Failure = new(AgentFailureCause.Auth),
                Message = Template(AttentionKind.SignInNeeded, null, status, AgentKind.Claude),
            };
        }
        var errorClass = error switch
        {
            "rate_limit" => ErrorClass.Rate,
            "billing_error" => ErrorClass.Quota,
            "oauth_org_not_allowed" or "account_on_hold" => ErrorClass.Auth,
            "overloaded" or "server_error" or "model_not_found" or "invalid_request" or "max_output_tokens" => ErrorClass.Model,
            _ => status switch { 402 => ErrorClass.Quota, 403 => ErrorClass.Auth, 429 => ErrorClass.Rate, >= 500 and <= 599 => ErrorClass.Model, _ => ErrorClass.Other },
        };
        var cause = errorClass switch { ErrorClass.Auth => AgentFailureCause.Auth, ErrorClass.Quota => AgentFailureCause.Quota, _ => AgentFailureCause.Unknown };
        return attention with { ErrorClass = errorClass, Failure = new(cause), Message = Template(AttentionKind.Error, errorClass, status, AgentKind.Claude) };
    }

    internal const string HostWedgeMessage = "Copilot's session stopped taking messages. Resume it to recover; a background agent's result may be missing.";

    internal static bool IsHostWedge(JsonElement data) =>
        Json.Str(data, "message") is { } m && m.Contains("session event delivery failed", StringComparison.Ordinal)
        && (m.Contains("did not acknowledge", StringComparison.Ordinal) || m.Contains("did not complete", StringComparison.Ordinal));

    // attention.message (#841, Engineering): composed by the host from the structured fields
    // alone, never from the agent's words. Redacting arbitrary error text is a blocklist that
    // never closed (Basic, _-joined keys, a repeated Bearer, camelCase keys in three rounds), and
    // this field reaches every client, HA and the phone. The CLI's turn-error notice is shown as
    // the same sentence (CopilotParser.MainText, #846). The words follow ui.md §6.13 (#814):
    // "Needs sign-in", "Not authorised", "Rate limited", "Agent error".
    internal const string EmptyResponseMessage = "Copilot returned no response. Sending your message again usually fixes it.";

    static readonly Dictionary<(AttentionKind, ErrorClass?), string> Templates = new()
    {
        [(AttentionKind.SignInNeeded, null)] = "{0} needs you to sign in again",
        [(AttentionKind.Error, ErrorClass.Auth)] = "{0} was not authorised",
        [(AttentionKind.Error, ErrorClass.Rate)] = "{0} hit a rate limit",
        [(AttentionKind.Error, ErrorClass.Quota)] = "{0} has used up its quota",
        [(AttentionKind.Error, ErrorClass.Model)] = "{0}'s model returned an error",
        [(AttentionKind.Error, ErrorClass.Network)] = "{0} couldn't reach its service",
        [(AttentionKind.Error, ErrorClass.Other)] = "{0} stopped with an error",
        [(AttentionKind.NotResponding, null)] = "{0} isn't responding",
    };

    internal static string Template(AttentionKind kind, ErrorClass? errorClass, int? status, AgentKind agent)
    {
        var words = Templates.GetValueOrDefault((kind, errorClass)) ?? Templates[(AttentionKind.Error, ErrorClass.Other)];
        // The name titles use (Creative 6675007095, ui.md §6.13): "Claude", never the product's
        // "Claude Code", so a notice and the session's line read the same.
        var name = agent switch { AgentKind.Copilot => "Copilot", AgentKind.Claude => "Claude", AgentKind.Codex => "Codex", _ => "The agent" };
        var code = status is >= 100 and <= 599 ? $" ({status})" : "";
        return string.Format(System.Globalization.CultureInfo.InvariantCulture, words, name) + code + ".";
    }
}
