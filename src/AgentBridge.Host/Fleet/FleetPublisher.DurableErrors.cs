using System.Globalization;
using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

public sealed partial class FleetPublisher
{
    static readonly JsonElement NoErrorKnown = JsonSerializer.SerializeToElement<object?>(null);
    bool durableErrorsFailedReported;
    // #9663 review: activations this run minted whose launch bind is not settled yet (its launch still launching), by session.
    readonly Dictionary<string, string> pendingBinds = new(StringComparer.Ordinal);

    // Decision 3 (#6398; roster-contract.md "Closed state, error recovery"): each published execution's activation and its
    // host-local durable error, committed before publication. Only an error or sign-in attention that began at or after this
    // process's start belongs to the activation and records it (a repeat keeps its since); older attention is the previous
    // execution's history and is never inherited. An explicit no-error-known is committed only when the activation has no
    // record and one coherent source snapshot (CaptureStopSafety) shows this same process, its transcript read and no attention
    // at all, as does the published row, and the activation was minted under this error store's generation (one minted before
    // the store lost or replaced its file may have had a record it no longer has); until then the row is unknown. Recovery is
    // the model seen answering (Session.AnsweredAt, the #800 rule) strictly after the recorded error began, in the same
    // activation: it clears the record once, a transition write. Attention that merely disappears (a retry prompt, an unreadable
    // delegate) or a missing AnsweredAt never clears, and attention the model has since answered past is not recorded again.
    // Not-responding is
    // derived from inactivity, not a structured error, so it is not recorded. A row with no process has no activation to bind
    // and carries no durable members; one whose start is unknown publishes unknown, as does a store that fails. Never a guess.
    Dictionary<string, (string Activation, string Support, object? Error)> DurableErrors(IEnumerable<(Session Session, SessionProcess? Process)> sessions,
        FleetActivations activations, DurableSessionErrors errors)
    {
        var result = new Dictionary<string, (string, string, object?)>(StringComparer.Ordinal);
        var coherent = source.CaptureStopSafety()?.Sessions.GroupBy(e => e.Session.Id, StringComparer.Ordinal)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single(), StringComparer.Ordinal);
        var failed = false;
        var rows = new HashSet<string>(StringComparer.Ordinal);
        // The store's generation is saved before any activation is minted under it (#6398); without it no row binds.
        try { errors.EnsureGeneration(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (!durableErrorsFailedReported) { log?.Invoke("fleet durable errors: store unavailable, support unknown"); }
            durableErrorsFailedReported = true;
            return result;
        }
        foreach (var (s, process) in sessions)
        {
            // A listed session whose process this poll cannot see keeps its pending bind; only a session gone from the rows drops it.
            rows.Add(s.Id);
            if (process is not { Id: > 0 }) { continue; }
            string activation;
            bool minted;
            try { activation = activations.Get(s.Id, process, errors.Generation, out minted); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed = true; continue; }
            // #9062 B2c: binding a launch's assignment never changes the row; a store that fails leaves it unknown. Only a freshly
            // saved activation binds: the saved activation is the fence, so a lost assignment file never replays an old launch. One
            // minted while its launch was still launching stays pending, and only that activation is asked again, until settled.
            try
            {
                if (minted || pendingBinds.GetValueOrDefault(s.Id) == activation)
                {
                    if (activated?.Invoke(s.Id, process, activation) == false) { pendingBinds[s.Id] = activation; } else { pendingBinds.Remove(s.Id); }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                pendingBinds.Remove(s.Id);
                log?.Invoke("fleet assignments: bind failed, assignment unknown");
            }
            if (process.StartedAt is not { } started) { result[s.Id] = (activation, "unknown", null); continue; }
            try
            {
                var known = errors.Read(activation);
                var answered = s.AnsweredAt;
                if (Observed(s.Attention) is { } error && s.Attention!.Since >= started && !(answered > s.Attention.Since))
                {
                    // A new episode after a recovery the model already showed starts its own since, not the recovered one's.
                    if (known?.Error is { } prior && answered > prior.Since) { errors.Clear(activation); }
                    known = errors.Record(activation, error.Kind, error.Category, error.Code, Min(s.Attention.Since, clock.GetUtcNow()));
                }
                else if (known?.Error is { } standing && answered is { } at && at > standing.Since) { known = errors.Clear(activation); }
                else if (known is null && s.Attention is null && coherent?.GetValueOrDefault(s.Id) is { TranscriptRead: true, Session.Attention: null } seen
                    && seen.Process == process && activations.ErrorGenerationOf(s.Id, activation) == errors.Generation) { known = errors.Clear(activation); }
                result[s.Id] = known is null ? (activation, "unknown", null) : (activation, "durable-v1", known.Error is { } stored
                    ? new { kind = stored.Kind, category = stored.Category, code = stored.Code, since = Stamp(stored.Since) } : NoErrorKnown);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failed = true;
                result[s.Id] = (activation, "unknown", null);
            }
        }
        foreach (var id in pendingBinds.Keys.Where(id => !rows.Contains(id)).ToList()) { pendingBinds.Remove(id); }
        if (failed && !durableErrorsFailedReported) { log?.Invoke("fleet durable errors: store unavailable, support unknown"); }
        durableErrorsFailedReported = failed;
        return result;
    }

    // The structured error kinds only, never their wording: code is the kind, or for kind error its category.
    static (string Kind, string Category, string Code)? Observed(Attention? attention) => attention?.Kind switch
    {
        AttentionKind.Error when (attention.ErrorClass ?? ErrorClass.Other).ToString().ToLowerInvariant() is var category => ("error", category, category),
        AttentionKind.SignInNeeded => ("sign-in-needed", "auth", "sign-in-needed"),
        _ => null,
    };

    static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}
