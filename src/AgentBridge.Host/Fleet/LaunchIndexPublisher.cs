using System.Collections.Concurrent;
using System.Text.Json;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Transport;

namespace AgentBridge.Host.Fleet;

// The launch-request index host side (roster-launch-request-index.md, L2; Eng grant Dec 13), behind the relay's launchIndexV1.
// Caller: before a remote fleet launch is sent, OpenAsync asks the relay to open its row (best effort: the launch never waits on
// the index). Target: every Tick, each committed launch-status row of a remote launch (principal agent:<caller device>/<session>)
// is put to the relay for this machine, naming that caller and session, at once when it changed and again every Reobserve; a put
// never moves the durable outcome time by itself. The journal does not keep registration (LaunchStatusLedger stores it false), so
// registration is the fleet publisher's evidence: a started launch whose session is live with the activation it bound to that
// session's process, a process started no later than the launch reported started (a later resume of the same session is another
// execution). Then registered is true with that activation; a started launch without it is unknown; before started, false.
public sealed class LaunchIndexPublisher : IDisposable
{
    public const string Capability = "launchIndexV1";
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(2), Reobserve = TimeSpan.FromSeconds(20), OpenWait = TimeSpan.FromSeconds(2);
    // A row nobody opened (yet: the caller's open can land late) is retried this long, then left alone.
    public static readonly TimeSpan NoRowFor = TimeSpan.FromSeconds(60);

    sealed record Sent(long Revision, string State, DateTimeOffset At, DateTimeOffset First, bool Done);

    readonly Func<IReadOnlyList<LaunchStatus>> read;
    readonly Func<string?> self;
    readonly TimeProvider time;
    readonly Action<string>? log;
    readonly ITimer? timer;
    // Test seam: answers a request in place of the relay connection.
    readonly Func<Func<long, object>, CancellationToken, Task<JsonElement?>>? send;
    readonly ConcurrentDictionary<string, Sent> sent = new(StringComparer.Ordinal);
    RelayClient? relay;
    int publishing;
    // The fleet publisher's binding: the session's current activation and its process start (FleetPublisher.ActivationOf).
    public Func<string, (string Activation, DateTimeOffset StartedAt)?>? ActivationOf { get; set; }

    public LaunchIndexPublisher(Func<IReadOnlyList<LaunchStatus>> read, Func<string?> self, TimeProvider? time = null, Action<string>? log = null)
        : this(read, self, time, log, null) { }

    internal LaunchIndexPublisher(Func<IReadOnlyList<LaunchStatus>> read, Func<string?> self, TimeProvider? time, Action<string>? log,
        Func<Func<long, object>, CancellationToken, Task<JsonElement?>>? send)
    {
        (this.read, this.self, this.time, this.log, this.send) = (read, self, time ?? TimeProvider.System, log, send);
        // With the test seam, tests drive PublishAsync themselves; a timer firing as they advance the clock would race them.
        timer = send is null ? this.time.CreateTimer(_ => _ = PublishAsync(), null, Tick, Tick) : null;
    }

    public void Attach(RelayClient? connection) => Volatile.Write(ref relay, connection);

    // The caller's open, before the envelope goes: the relay derives the scope from this socket's device and the session. Any
    // failure is logged by code only and the launch goes on; the index then has no row, which a reader treats as HOLD.
    public async Task OpenAsync(string targetDevice, string requestId, string session, CancellationToken ct = default)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(OpenWait);
        string? error;
        // The open's own wait ending is a timeout, logged; the caller's cancel is the caller's and goes on to it; anything else is logged by type only.
        try { error = Error(await RequestAsync(id => new { t = "launch-index-open", id, machine = targetDevice, requestId, principal = session }, wait.Token)); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { error = "timeout"; }
        catch (Exception e) when (e is not OperationCanceledException) { error = $"failed: {e.GetType().Name}"; }
        if (error is not null) { log?.Invoke($"launch index: open {error}"); }
    }

    // At most this many puts in flight: the relay answers two launch-index requests per connection at a time.
    const int Concurrency = 2;

    // L3: the caller's own row, by its exact primary or alias key, and how long the round trip took (freshness is judged on the
    // relay's store time plus that, never on this host's clock); a null reply when the relay has no launch index or did not answer.
    public async Task<(JsonElement? Reply, TimeSpan Took)> ReadAsync(string target, string? request, string? sourceRequest, string session, CancellationToken ct = default)
    {
        var started = time.GetTimestamp();
        var reply = await RequestAsync(id => request is not null ? new { t = "launch-index-get", id, machine = target, requestId = request, principal = session }
            : (object)new { t = "launch-index-get", id, machine = target, sourceRequestId = sourceRequest, principal = session }, ct);
        return (reply, time.GetElapsedTime(started));
    }

    // The design's recovery table (roster-launch-request-index.md "Recovery decisions"): what a caller may conclude, never a relaunch.
    // Only a fresh started row with a verified registration and both execution IDs reports a bound execution; anything partial,
    // stale, expired, gated or missing is hold, with the exact gap as its reason.
    // now: at the latest, the relay's store time of the answer plus the whole round trip.
    public static LaunchIndexAnswer Decide(JsonElement? reply, TimeSpan took)
    {
        if (Error(reply) is { } error) { return new("hold", error == "unavailable" ? "indexUnavailable" : error); }
        var r = reply!.Value;
        if (!r.TryGetProperty("view", out var view) || !view.TryGetProperty("at", out var at) || !at.TryGetDateTimeOffset(out var storeTime))
        { return new("hold", "unknown"); }
        var now = storeTime + took;
        var answer = r.TryGetProperty("answer", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
        if (answer != "found" || !r.TryGetProperty("request", out var q) || q.ValueKind != JsonValueKind.Object)
        { return new("hold", answer switch { "none" => "noRetainedRow", "expired" => "expired", "ambiguous" => "ambiguous", _ => "unknown" }); }
        string? Text(string name) => q.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var outcome = Text("outcome");
        var seen = new LaunchIndexAnswer("hold", null, outcome, Text("sessionId"), Text("activationId"), Text("expiresAt"));
        var stale = !q.TryGetProperty("observations", out var obs) || obs.ValueKind != JsonValueKind.Array
            || obs.EnumerateArray().Any(o => !o.TryGetProperty("expiresAt", out var e) || !e.TryGetDateTimeOffset(out var at) || at <= now);
        if (stale) { return seen with { Reason = "staleObservation" }; }
        // The result horizon too: a row read just before it, delivered after it, is expired.
        if (!q.TryGetProperty("expiresAt", out var horizon) || !horizon.TryGetDateTimeOffset(out var until) || until <= now) { return seen with { Reason = "expired" }; }
        var registered = q.TryGetProperty("registered", out var reg) && reg.ValueKind == JsonValueKind.True;
        return outcome switch
        {
            "starting" => seen with { Decision = "inProgress" },
            "started" when registered && seen.SessionId is not null && seen.ActivationId is not null => seen with { Decision = "started" },
            "started" => seen with { Reason = "unregistered" },
            "failed" or "refused" => seen with { Decision = outcome },
            _ => seen with { Reason = "uncertain" },
        };
    }

    internal async Task PublishAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref publishing, 1) == 1) { return; }
        try
        {
            if (self() is not { } me) { return; }
            var rows = read();
            // Keyed by principal and request: two callers may use the same request ID, each in its own scope.
            var due = new List<(string Key, LaunchStatus Row, string Caller, string Session)>();
            foreach (var row in rows)
            {
                if (Remote(row.Principal, me, out var caller, out var session)) { due.Add((row.Principal + "\n" + row.Request, row, caller, session)); }
            }
            await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct },
                async (d, token) => await PutAsync(d.Key, d.Row, me, d.Caller, d.Session, token));
            foreach (var gone in sent.Keys.Except(due.Select(d => d.Key))) { sent.TryRemove(gone, out _); }
        }
        catch (Exception e) when (e is not OperationCanceledException) { log?.Invoke($"launch index: publish failed: {e.GetType().Name}"); }
        finally { Volatile.Write(ref publishing, 0); }
    }

    async Task PutAsync(string key, LaunchStatus row, string me, string caller, string session, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var sessionId = row.Session is { } s && Guid.TryParse(s, out var g) ? g.ToString("D") : null;
        var registered = row.Outcome == "started" ? (bool?)null : false;
        string? activationId = null;
        if (row.Outcome == "started" && row.Session is { } raw && ActivationOf?.Invoke(raw) is { } bound && bound.StartedAt <= row.Time)
        { (activationId, registered) = (bound.Activation, true); }
        var state = string.Join('|', row.Outcome, sessionId, activationId, row.Permissions, registered, row.SourceRequest);
        sent.TryGetValue(key, out var last);
        if (last is { Done: true } || last is not null && last.State == state && now - last.At < Reobserve) { return; }
        var revision = last?.Revision ?? 1;
        var reply = await RequestAsync(id => new
        {
            t = "launch-index-put", id, machine = me, callerDevice = caller, principal = session, requestId = row.Request, revision,
            outcome = row.Outcome, sessionId, activationId, permissions = row.Permissions, registered, sourceRequestId = row.SourceRequest, changedAt = row.Time,
        }, ct);
        var first = last?.First ?? now;
        sent[key] = Error(reply) switch
        {
            null => new(revision + 1, state, now, first, false),
            // The relay's current revision (this host restarted, or an earlier reply was lost): resend at it next tick.
            "stale" when reply!.Value.TryGetProperty("revision", out var r) && r.TryGetInt64(out var current) => new(current, "", now, first, false),
            "no-row" => new(revision, "", now, first, now - first >= NoRowFor),
            "expired" or "conflict" or "bad-request" or "stale" => new(revision, state, now, first, true),
            _ => new(revision, "", now, first, false),
        };
    }

    // A remote fleet launch's journal principal: agent:<caller device>/<session>, from another device than this one.
    static bool Remote(string? principal, string me, out string caller, out string session)
    {
        (caller, session) = ("", "");
        if (principal is null || !principal.StartsWith("agent:", StringComparison.Ordinal) || principal.IndexOf('/') is not (> 6 and var slash)) { return false; }
        (caller, session) = (principal[6..slash], principal[(slash + 1)..]);
        return caller.Length == 32 && caller.All(char.IsAsciiHexDigit) && !caller.Equals(me, StringComparison.OrdinalIgnoreCase) && session.Length > 0;
    }

    async Task<JsonElement?> RequestAsync(Func<long, object> message, CancellationToken ct)
    {
        try
        {
            if (send is not null) { return await send(message, ct); }
            return Volatile.Read(ref relay) is { } r && r.Capabilities.Contains(Capability) ? await r.SeatRequestAsync(message, ct) : null;
        }
        catch (Exception e) when (e is TimeoutException or IOException or System.Net.WebSockets.WebSocketException or ObjectDisposedException) { return null; }
    }

    static string? Error(JsonElement? reply) => reply is not { ValueKind: JsonValueKind.Object } r || !r.TryGetProperty("error", out var e) ? "unavailable"
        : e.ValueKind switch { JsonValueKind.Null => null, JsonValueKind.String => e.GetString(), _ => "unavailable" };

    public void Dispose() => timer?.Dispose();
}

// What the launch index lets a caller conclude about its own remote launch: inProgress, started (a bound execution to re-fence
// before acting), failed or refused (reported, no retry granted), or hold with the reason. Never "launch again".
public sealed record LaunchIndexAnswer(string Decision, string? Reason = null, string? Outcome = null, string? SessionId = null, string? ActivationId = null,
    string? ExpiresAt = null);
