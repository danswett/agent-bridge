using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Host.Fleet;

// review-records.md S4b-1 (gap 1), dark behind review.consumer. After this host's coordinator claims a head's needed families, the host
// starts one reader per family and hands the claim to it; the reader writes its own verdict (S4b-2). A handover keeps the lease, so
// the host renews it as the reader while the reader runs here and its record is not final. Once the reader is gone the lease lapses
// within 15 minutes, because the relay takes no release from a session it no longer publishes. A claim never handed over is released.
public sealed partial class ReviewReaders(Func<Func<long, object>, CancellationToken, Task<JsonElement?>> send,
    Func<ReviewReaders.Launch, CancellationToken, Task<string?>> launch, Func<string, bool> running,
    IReadOnlyDictionary<string, string> models, TimeProvider? time = null, Action<string>? log = null, string profile = "default")
{
    // What one reader is started with. launch answers the reader's session once it registers here, or null if it did not start.
    // Coordinator: the chief seat holder that claimed the family; S4b-3 starts a reader only while it still holds the seat.
    public sealed record Launch(string Repository, int Pr, string Head, string Family, string Model, string Prompt, string Coordinator);
    // The read a handed-over reader session holds. S4b-2's verdict takes the family from here, never from the reader.
    public sealed record Reading(string Repository, int Pr, string Head, string Family);
    // Retry: until the new reader is published, a handover to it is not-allowed.
    public static readonly TimeSpan Retry = TimeSpan.FromSeconds(15), HandoverWindow = TimeSpan.FromMinutes(10),
        Renewal = TimeSpan.FromMinutes(5), Longest = TimeSpan.FromHours(3), Lease = TimeSpan.FromMinutes(15);
    // Readers this host runs at once; a hint beyond it releases its claim and launches nothing.
    public const int MaxReaders = 8;
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly ConcurrentDictionary<string, Reading> readings = new(StringComparer.OrdinalIgnoreCase);
    // Launched readers count against MaxReaders until they stop, handed over or not; starting counts launches still in flight.
    readonly object gate = new();
    readonly HashSet<string> launched = new(StringComparer.OrdinalIgnoreCase);
    int starting;

    public Reading? Of(string session) => readings.TryGetValue(session, out var r) ? r : null;

    // S4b-2: a reader's own verdict, as the session the host verified. The record key and the family are the reading this host handed
    // that session; a reader naming any other head, or a session holding none, is refused here and nothing is sent.
    public async Task<string?> VerdictAsync(string session, string repository, int pr, string head, string verdict, string? summary, CancellationToken ct = default)
    {
        if (Of(session) is not { } r || !string.Equals(r.Repository, repository, StringComparison.OrdinalIgnoreCase) || r.Pr != pr || r.Head != head)
        { return "not-reading"; }
        // Once sent, no answer is not a refusal: the relay may have written it. That is `unknown`, as the relay says when its own commit is uncertain.
        JsonElement? reply;
        try
        {
            reply = await send(id => new { t = "review-verdict", id, repository = r.Repository, pr = r.Pr, head = r.Head,
                family = r.Family, readerSession = session, verdict, summary }, ct);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return "unknown"; }
        // The relay answers unavailable for any failure in its handler, a submit that may have landed among them, so from it that is unknown.
        return Outcome(reply) is var code && code == "unavailable" ? "unknown" : code;
    }

    // The definite refusals: each is a verdict that was not written. Any other code may still have been written.
    internal static readonly HashSet<string> Refusals = ["not-reading", "not-allowed", "bad-request", "final", "stale", "held", "conflict",
        "handover-pending", "too-many", "unavailable", "busy", "needs-device-approval"];

    // The relay always sends error: null once written, or a code. Anything outside the closed set may still have been written, so it is unknown.
    internal static string? Outcome(JsonElement? reply)
    {
        try
        {
            return reply is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("error", out var e)
                ? e.ValueKind == JsonValueKind.Null ? null : e.ValueKind == JsonValueKind.String && e.GetString() is { } code && Refusals.Contains(code) ? code : "unknown"
                : "unknown";
        }
        catch (InvalidOperationException) { return "unknown"; }                 // an escaped lone surrogate cannot be decoded
    }

    public Task RunAsync(string repository, int pr, string head, string coordinator, IReadOnlyList<string> families, CancellationToken ct = default) =>
        Task.WhenAll(families.Select(family => ReadAsync(repository, pr, head, coordinator, family, ct)));

    async Task ReadAsync(string repository, int pr, string head, string coordinator, string family, CancellationToken ct)
    {
        var model = models.TryGetValue(family, out var m) ? m : null;
        var what = $"{family} reader for {repository}#{pr}";
        // A frame's error code; a send that throws is as unknown as one never answered.
        async Task<string?> Send(string t, string session, string? to = null, CancellationToken? token = null)
        {
            try
            {
                return ReviewNeedClaimer.Error(await (to is not null
                    ? send(id => new { t, id, repository, pr, head, family, readerSession = session, toSession = to }, token ?? ct)
                    : t == "review-claim" ? send(id => new { t, id, repository, pr, head, family, readerSession = session, model }, token ?? ct)
                    : send(id => new { t, id, repository, pr, head, family, readerSession = session }, token ?? ct)));
            }
            catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException)) { return "unavailable"; }
        }
        // Whether the claim may still be the coordinator's: if so, every way out releases it, cancellation included.
        var held = true;
        // The coordinator claimed just before this; a handover keeps that lease. The reader's three hours run from here too.
        var leaseEnd = clock.GetUtcNow() + Lease;
        var end = clock.GetUtcNow() + Longest;
        void Hand(string reader)
        {
            held = false;
            readings[reader] = new(repository, pr, head, family);
            log?.Invoke($"review readers: {what} handed to session {reader[..Math.Min(8, reader.Length)]}");
        }
        try
        {
            string? reader = null;
            if (model is null || !Repository().IsMatch(repository) || pr < 1 || !Head().IsMatch(head)) { log?.Invoke("review readers: not started for a malformed head"); }
            else if (!Reserve()) { log?.Invoke($"review readers: {what} not started ({MaxReaders} already run here)"); }
            else
            {
                try { reader = await launch(new(repository, pr, head, family, model, Prompt(repository, pr, head, family, profile), coordinator), ct); }
                catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException)) { log?.Invoke($"review readers: {what} not started ({e.GetType().Name})"); }
                finally { Started(reader); }
            }
            if (reader is null) { return; }
            var until = clock.GetUtcNow() + HandoverWindow;
            // A handover is taken once, so after an unanswered attempt `stale` or `not-allowed` may mean it landed; the reader settles it.
            var unanswered = false;
            var owned = false;
            string? error;
            while ((error = await Send("review-handover", coordinator, reader)) is not null && !(error == "stale" && unanswered))
            {
                if (unanswered && error == "not-allowed" && await Send("review-claim", reader) is null) { owned = true; break; }
                unanswered |= error is "unavailable" or "unknown";
                if (error is not ("not-allowed" or "unavailable" or "busy" or "unknown") || clock.GetUtcNow() + Retry >= until || !running(reader))
                {
                    // Out of retries with a handover that may have landed unanswered: the reader's own claim settles it before any release.
                    // A probe that is itself unanswered is retried within the coordinator's lease; only a definite answer releases.
                    if (unanswered && running(reader))
                    {
                        var probe = await Send("review-claim", reader);
                        while (probe is "unavailable" or "busy" or "unknown" && clock.GetUtcNow() + Retry < leaseEnd && running(reader))
                        {
                            await Task.Delay(Retry, clock, ct);
                            probe = await Send("review-claim", reader);
                        }
                        if (probe is null) { owned = true; break; }
                        error = probe;
                    }
                    log?.Invoke($"review readers: {what} not handed over ({error}); its claim is released");
                    return;
                }
                await Task.Delay(Retry, clock, ct);
            }
            var landed = error is null || owned;
            try
            {
                if (landed) { Hand(reader); }
                // Handover keeps the coordinator's lease, so the reader renews at once rather than five minutes on, and retries promptly
                // within that lease (or, while the handover is unsettled, within the handover window).
                string? renewal = null;
                if (!owned)
                {
                    var bound = landed ? leaseEnd : until;
                    renewal = await Send("review-claim", reader);
                    while (Recoverable(renewal) && clock.GetUtcNow() + Retry < bound && running(reader))
                    {
                        await Task.Delay(Retry, clock, ct);
                        renewal = await Send("review-claim", reader);
                    }
                    if (!landed)
                    {
                        if (renewal is not null)
                        {
                            log?.Invoke($"review readers: {what} not handed over ({renewal}); its claim is released");
                            return;
                        }
                        Hand(reader);
                    }
                }
                for (; renewal is null || Recoverable(renewal);)
                {
                    await Task.Delay(Renewal, clock, ct);
                    if (clock.GetUtcNow() >= end || !running(reader)) { break; }
                    renewal = await Send("review-claim", reader);
                }
            }
            finally { readings.TryRemove(reader, out _); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (e is not OutOfMemoryException) { log?.Invoke($"review readers: {what} stopped ({e.GetType().Name})"); }
        finally
        {
            if (held)
            {
                // Its own bound, so a stopping host still lets the claim go rather than leave it to lapse.
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30), clock);
                try
                {
                    if (await Send("review-release", coordinator, token: cleanup.Token) is { } error) { log?.Invoke($"review readers: {what} claim not released ({error})"); }
                }
                catch (OperationCanceledException) { log?.Invoke($"review readers: {what} claim not released (timeout)"); }
            }
        }
    }

    // Passing refusals: unanswered, contended, possibly committed, or a reader briefly unpublished. final, held and the rest end it.
    static bool Recoverable(string? error) => error is "unavailable" or "busy" or "unknown" or "not-allowed";

    bool Reserve()
    {
        lock (gate)
        {
            launched.RemoveWhere(s => !running(s));
            if (launched.Count + starting >= MaxReaders) { return false; }
            starting++;
            return true;
        }
    }

    void Started(string? reader)
    {
        lock (gate)
        {
            starting--;
            if (reader is not null) { launched.Add(reader); }
        }
    }

    // The reader's whole brief. Only validated values reach it: an owner/name, a number, a 40-hex head and the serving profile, named
    // when not the default so the verdict reaches this host.
    internal static string Prompt(string repository, int pr, string head, string family, string profile = "default") =>
        $"You are the {family} reader for pull request {repository}#{pr} at head {head}. Read that pull request's full change at exactly "
        + "this head; if its head has moved on, stop without a verdict. Change nothing and post nothing on GitHub. When you are done, record "
        + $"your verdict once with: agent-bridge-host review verdict --repository {repository} --pr {pr} --head {head}{(profile == "default" ? "" : " --profile " + profile)} --verdict CLEAN "
        + "(or --verdict \"NOT CLEAN\") --summary-file <file>, where the file holds at most 4 KB of findings with no source text and no "
        + "secrets. Then end your turn; this session ends once it is idle.";

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9._-]{1,100}\z")]
    internal static partial Regex Repository();
    [GeneratedRegex(@"^[0-9a-f]{40}\z")]
    internal static partial Regex Head();}
