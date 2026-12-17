using AgentBridge.Roster;

namespace AgentBridge.Relay;

// One trusted-roster listing of a live session; only the authenticated account's rows may resolve.
public sealed record RelayMessageTargetEntry(string Account, string Host, string Session);

// Implemented by a trusted roster adapter, never by sender-supplied data.
public interface IRelayMessageTargetRoster
{
    Task<IReadOnlyList<RelayMessageTargetEntry>> EntriesAsync(string account, CancellationToken ct);
}

public enum RelayMessageTargetProblem
{ None, BadRequest, Unknown, Ambiguous, OtherAccount, Unavailable, KeyChanged, KeyUnavailable }

// KeyVersion is the trusted-roster-verified target key version the resolution is bound to, when keys are bound.
public sealed record RelayMessageTargetResolution(string? Host, string? Session, RelayMessageTargetProblem Problem,
    long? KeyVersion = null)
{
    public string? Code => Problem switch
    {
        RelayMessageTargetProblem.None => null,
        RelayMessageTargetProblem.BadRequest => "bad-request",
        RelayMessageTargetProblem.Unknown => "target-unknown",
        RelayMessageTargetProblem.Ambiguous => "target-ambiguous",
        RelayMessageTargetProblem.OtherAccount => "target-other-account",
        RelayMessageTargetProblem.KeyChanged => "key-changed",
        RelayMessageTargetProblem.KeyUnavailable => "key-unavailable",
        _ => "unavailable"
    };
}

// Inert: resolves a sender's target to exactly one roster host/session or a typed failure, never a guess.
// With keys bound, the target must also hold a key record the current trusted roster verifies at exactly
// the sender's pinned version: a rotated, unpublished or unapproved key refuses, never resolves to a guess.
public sealed class RelayMessageTargetResolver
{
    static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    readonly IRelayMessageTargetRoster roster;
    readonly ILogger<RelayMessageTargetResolver> log;
    readonly TimeProvider? time;
    readonly RelayTargetKeyStore? keys;
    readonly IRelayMessageRoster? trusted;

    public RelayMessageTargetResolver(IRelayMessageTargetRoster roster, ILogger<RelayMessageTargetResolver> log,
        TimeProvider? time = null, RelayTargetKeyStore? keys = null, IRelayMessageRoster? trusted = null)
    {
        if ((keys is null) != (trusted is null)) { throw new ArgumentException("Bind keys with their trusted roster."); }
        (this.roster, this.log, this.time, this.keys, this.trusted) = (roster, log, time, keys, trusted);
    }

    // A key-bound resolver refuses any put without a positive pinned key version; callers check this before
    // reading storage, so an omitted pin is bad-request rather than a stored receipt or storage error.
    public bool RequiresKeyVersion => keys is not null;

    public Task<RelayMessageTargetResolution> ResolveAsync(string account, string? requestedAccount,
        string? host, string? session, CancellationToken ct = default) =>
        ResolveAsync(account, requestedAccount, host, session, null, ct);

    public async Task<RelayMessageTargetResolution> ResolveAsync(string account, string? requestedAccount,
        string? host, string? session, long? keyVersion, CancellationToken ct = default)
    {
        var resolution = await TryResolveAsync(account, requestedAccount, host, session, keyVersion, ct);
        if (resolution.Code is { } code) { log.LogWarning("Relay message target refused: {Code}", code); }
        return resolution;
    }

    async Task<RelayMessageTargetResolution> TryResolveAsync(string account, string? requestedAccount,
        string? host, string? session, long? keyVersion, CancellationToken ct)
    {
        if (!RelayTargetKeyStore.Account(account) || (host is not null && !Wire.IsDeviceId(host)) || !IsSession(session) ||
            (requestedAccount is not null && !RelayTargetKeyStore.Account(requestedAccount)) ||
            (keys is not null && keyVersion is not > 0))
        { return Fail(RelayMessageTargetProblem.BadRequest); }
        if (requestedAccount is not null && requestedAccount != account) { return Fail(RelayMessageTargetProblem.OtherAccount); }
        ct.ThrowIfCancellationRequested();
        IReadOnlyList<RelayMessageTargetEntry> rows;
        using var timeout = new CancellationTokenSource(Deadline, time ?? TimeProvider.System);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            rows = await roster.EntriesAsync(account, deadline.Token).WaitAsync(deadline.Token) ??
                throw new InvalidDataException();
            // A synchronous read returns a completed task, which WaitAsync never checks against the token.
            deadline.Token.ThrowIfCancellationRequested();
        }
        catch (Exception e) when (!ct.IsCancellationRequested && Outage(e))
        { return Fail(RelayMessageTargetProblem.Unavailable); }
        var listed = rows.Where(row => row is not null && RelayTargetKeyStore.Account(row.Account) &&
                row.Host is not null && Wire.IsDeviceId(row.Host) &&
                IsSession(row.Session) && row.Session == session &&
                (host is null || string.Equals(row.Host, host, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var own = listed.Where(row => row.Account == account)
            .Select(row => row.Host.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
        if (own.Count != 1)
        {
            return Fail(own.Count > 1 ? RelayMessageTargetProblem.Ambiguous :
                listed.Count > 0 ? RelayMessageTargetProblem.OtherAccount : RelayMessageTargetProblem.Unknown);
        }
        if (keys is null) { return new(own[0], session, RelayMessageTargetProblem.None); }
        try
        {
            // The key record must verify against the account's current trusted roster, read for this resolution.
            var current = await trusted!.CurrentAsync(account, deadline.Token).WaitAsync(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (current is null) { return Fail(RelayMessageTargetProblem.Unavailable); }
            var key = await keys.LookupAsync(account, own[0], current, keyVersion, deadline.Token);
            return new(own[0], session, RelayMessageTargetProblem.None, key.KeyVersion);
        }
        catch (RelayKeyException e) when (!ct.IsCancellationRequested)
        {
            return Fail(e.Code switch
            {
                "key-changed" => RelayMessageTargetProblem.KeyChanged,
                "unavailable" => RelayMessageTargetProblem.Unavailable,
                // An unpublished, unapproved, mismatched or unverifiable record never yields a key to seal to.
                _ => RelayMessageTargetProblem.KeyUnavailable
            });
        }
        catch (Exception e) when (!ct.IsCancellationRequested && (Outage(e) || e is InvalidOperationException or RosterFormatException))
        { return Fail(RelayMessageTargetProblem.Unavailable); }
    }

    static bool Outage(Exception e) => e is IOException or TimeoutException or InvalidDataException or
        System.Text.Json.JsonException or HttpRequestException or Azure.RequestFailedException or
        Azure.Identity.AuthenticationFailedException or OperationCanceledException;

    internal static bool IsSession(string? session) =>
        !string.IsNullOrWhiteSpace(session) && session.Length <= 256 && !session.Any(char.IsControl);

    static RelayMessageTargetResolution Fail(RelayMessageTargetProblem problem) => new(null, null, problem);
}
