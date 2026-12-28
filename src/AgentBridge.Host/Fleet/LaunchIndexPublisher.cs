using System.Collections.Concurrent;
using System.Text.Json;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Transport;

namespace AgentBridge.Host.Fleet;

// The launch-request index host side (roster-launch-request-index.md, L2; Eng grant Dec 13), behind the relay's launchIndexV1.
// Caller: before a remote fleet launch is sent, OpenAsync asks the relay to open its row (best effort: the launch never waits on
// the index). Target: every Tick, each committed launch-status row of a remote launch (principal agent:<caller device>/<session>)
// is put to the relay for this machine, naming that caller and session, at once when it changed and again every Reobserve; a put
// never moves the durable outcome time by itself. This host's journal has no activation ID yet, so registration is published as
// false or unknown, never true.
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
    // Each journal fact belongs to the account it was first seen under (review, #7270): one from the account before is never
    // published under the next. Keyed as sent is; guarded by gate.
    readonly Dictionary<string, string?> origins = new(StringComparer.Ordinal);
    readonly Lock gate = new();
    // An origin no account has: facts the journal held when the host started with no account recorded (before #9570), never published (review, #9551).
    const string Recovered = "\0recovered";
    string? account;
    bool bound;

    // The account the journal records a new fact under (#9570): the one bound, so a fact and its origin always agree. Read
    // without the gate: the journal reads it under its own lock, which Bind's read of the journal takes under the gate (review, #9551).
    public string? Account => Volatile.Read(ref account);
    // Moves with every account change: a batch built under one account sends nothing after it, and records nothing (review, #9551).
    long generation;
    RelayClient? relay;
    int publishing;

    public LaunchIndexPublisher(Func<IReadOnlyList<LaunchStatus>> read, Func<string?> self, TimeProvider? time = null, Action<string>? log = null)
        : this(read, self, time, log, null) { }

    internal LaunchIndexPublisher(Func<IReadOnlyList<LaunchStatus>> read, Func<string?> self, TimeProvider? time, Action<string>? log,
        Func<Func<long, object>, CancellationToken, Task<JsonElement?>>? send)
    {
        (this.read, this.self, this.time, this.log, this.send) = (read, self, time ?? TimeProvider.System, log, send);
        // With the test seam, tests drive PublishAsync themselves; a timer firing as they advance the clock would race them.
        timer = send is null ? this.time.CreateTimer(_ => _ = PublishAsync(), null, Tick, Tick) : null;
    }

    // A connection opened for the account before a sign-in and attached after it is never used for the next (review, #9551).
    public void Attach(RelayClient? connection)
    {
        lock (gate)
        {
            if (connection is not null && bound && connection.AccountId != account) { return; }
            Volatile.Write(ref relay, connection);
        }
    }

    internal RelayClient? Attached => Volatile.Read(ref relay);

    // Program binds the signed-in account at start and again on a sign-in, before the connection starts over: every fact the
    // journal holds then is the account before's (at start, an unknown one's), and what was sent for it is forgotten. The
    // connection is the account before's too, so none is used until the next is attached.
    public void Bind(string? to)
    {
        lock (gate)
        {
            if (!bound || to != account)
            {
                foreach (var row in read()) { origins.TryAdd(Key(row), row.Account ?? (bound ? account : Recovered)); }
                sent.Clear();
                generation++;
                if (bound) { Volatile.Write(ref relay, null); }
            }
            bound = true;
            Volatile.Write(ref account, to);
        }
    }

    bool Current(long batch) { lock (gate) { return batch == generation; } }

    static string Key(LaunchStatus row) => row.Principal + "\n" + row.Request;

    // The caller's open, before the envelope goes: the relay derives the scope from this socket's device and the session. Any
    // failure is logged by code only and the launch goes on; the index then has no row, which a reader treats as HOLD. It goes only
    // for the launch's own account, still the bound one, on that account's connection (review, #7270).
    public async Task OpenAsync(string targetDevice, string requestId, string session, string? account, CancellationToken ct = default)
    {
        RelayClient? link;
        lock (gate)
        {
            link = Volatile.Read(ref relay);
            if (bound && account != this.account || link is not null && link.AccountId != account) { log?.Invoke("launch index: open skipped: account"); return; }
        }
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(OpenWait);
        string? error;
        // The open's own wait ending is a timeout, logged; the caller's cancel is the caller's and goes on to it; anything else is logged by type only.
        try { error = Error(await RequestAsync(id => new { t = "launch-index-open", id, machine = targetDevice, requestId, principal = session }, wait.Token, link)); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { error = "timeout"; }
        catch (Exception e) when (e is not OperationCanceledException) { error = $"failed: {e.GetType().Name}"; }
        if (error is not null) { log?.Invoke($"launch index: open {error}"); }
    }

    // At most this many puts in flight: the relay answers two launch-index requests per connection at a time.
    const int Concurrency = 2;

    internal async Task PublishAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref publishing, 1) == 1) { return; }
        try
        {
            if (self() is not { } me) { return; }
            var rows = read();
            var now = time.GetUtcNow();
            // Keyed by principal and request: two callers may use the same request ID, each in its own scope.
            var due = new List<(string Key, LaunchStatus Row, string Caller, string Session)>();
            long batch;
            RelayClient? link;
            lock (gate)
            {
                (batch, link) = (generation, Volatile.Read(ref relay));
                foreach (var row in rows)
                {
                    var key = Key(row);
                    if (!origins.TryGetValue(key, out var origin)) { origins[key] = origin = row.Account ?? account; }
                    // Past the relay's launch horizon (the journal's own retention) a row is expired evidence: a late open must not revive it.
                    if (origin == account && now - row.Time < LaunchStatusLedger.Retention && Remote(row.Principal, me, out var caller, out var session))
                    { due.Add((key, row, caller, session)); }
                }
                foreach (var gone in origins.Keys.Except(rows.Select(Key)).ToList()) { origins.Remove(gone); }
            }
            await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct },
                async (d, token) => await PutAsync(d.Key, d.Row, me, d.Caller, d.Session, batch, link, token));
            if (!Current(batch)) { return; }
            foreach (var gone in sent.Keys.Except(due.Select(d => d.Key))) { sent.TryRemove(gone, out _); }
        }
        catch (Exception e) when (e is not OperationCanceledException) { log?.Invoke($"launch index: publish failed: {e.GetType().Name}"); }
        finally { Volatile.Write(ref publishing, 0); }
    }

    async Task PutAsync(string key, LaunchStatus row, string me, string caller, string session, long batch, RelayClient? link, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        // Review (#9551): a put that waited behind the limit goes only under the account it was built for and inside the horizon.
        if (!Current(batch) || now - row.Time >= LaunchStatusLedger.Retention) { return; }
        var registered = row.Registered ? (bool?)null : false;
        var sessionId = row.Session is { } s && Guid.TryParse(s, out var g) ? g.ToString("D") : null;
        var state = string.Join('|', row.Outcome, sessionId, row.Permissions, registered, row.SourceRequest);
        sent.TryGetValue(key, out var last);
        // Done holds only the state it was refused for: a conflict on a stale `starting` must not swallow the `started` after it. A row
        // nobody opened (no state kept) stays left alone.
        if (last is { Done: true } && (last.State == state || last.State.Length == 0) || last is { Done: false } && last.State == state && now - last.At < Reobserve) { return; }
        var revision = last?.Revision ?? 1;
        var reply = await RequestAsync(id => new
        {
            t = "launch-index-put", id, machine = me, callerDevice = caller, principal = session, requestId = row.Request, revision,
            outcome = row.Outcome, sessionId, permissions = row.Permissions, registered, sourceRequestId = row.SourceRequest, changedAt = row.Time,
        }, ct, link);
        var first = last?.First ?? now;
        // A reply from the account before is not this account's to keep.
        if (!Current(batch)) { return; }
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

    // A put goes only on the connection its batch was built with (review, #9551); an open, on the one its account was checked against (review, #7270).
    async Task<JsonElement?> RequestAsync(Func<long, object> message, CancellationToken ct, RelayClient? link)
    {
        try
        {
            if (send is not null) { return await send(message, ct); }
            return link is not null && link.Capabilities.Contains(Capability) ? await link.SeatRequestAsync(message, ct) : null;
        }
        catch (Exception e) when (e is TimeoutException or IOException or System.Net.WebSockets.WebSocketException or ObjectDisposedException) { return null; }
    }

    static string? Error(JsonElement? reply) => reply is not { ValueKind: JsonValueKind.Object } r || !r.TryGetProperty("error", out var e) ? "unavailable"
        : e.ValueKind switch { JsonValueKind.Null => null, JsonValueKind.String => e.GetString(), _ => "unavailable" };

    public void Dispose() => timer?.Dispose();
}
