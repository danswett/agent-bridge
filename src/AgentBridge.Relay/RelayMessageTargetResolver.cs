namespace AgentBridge.Relay;

// One trusted-roster listing of a live session; only the authenticated account's rows may resolve.
public sealed record RelayMessageTargetEntry(string Account, string Host, string Session);

// Implemented by a trusted roster adapter, never by sender-supplied data.
public interface IRelayMessageTargetRoster
{
    Task<IReadOnlyList<RelayMessageTargetEntry>> EntriesAsync(string account, CancellationToken ct);
}

public enum RelayMessageTargetProblem { None, BadRequest, Unknown, Ambiguous, OtherAccount, Unavailable }

public sealed record RelayMessageTargetResolution(string? Host, string? Session, RelayMessageTargetProblem Problem)
{
    public string? Code => Problem switch
    {
        RelayMessageTargetProblem.None => null,
        RelayMessageTargetProblem.BadRequest => "bad-request",
        RelayMessageTargetProblem.Unknown => "target-unknown",
        RelayMessageTargetProblem.Ambiguous => "target-ambiguous",
        RelayMessageTargetProblem.OtherAccount => "target-other-account",
        _ => "unavailable"
    };
}

// Inert: resolves a sender's target to exactly one roster host/session or a typed failure, never a guess.
public sealed class RelayMessageTargetResolver(IRelayMessageTargetRoster roster, ILogger<RelayMessageTargetResolver> log,
    TimeProvider? time = null)
{
    static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    public async Task<RelayMessageTargetResolution> ResolveAsync(string account, string? requestedAccount,
        string? host, string? session, CancellationToken ct = default)
    {
        var resolution = await TryResolveAsync(account, requestedAccount, host, session, ct);
        if (resolution.Code is { } code) { log.LogWarning("Relay message target refused: {Code}", code); }
        return resolution;
    }

    async Task<RelayMessageTargetResolution> TryResolveAsync(string account, string? requestedAccount,
        string? host, string? session, CancellationToken ct)
    {
        if (!RelayTargetKeyStore.Account(account) || (host is not null && !Wire.IsDeviceId(host)) || !IsSession(session) ||
            (requestedAccount is not null && !RelayTargetKeyStore.Account(requestedAccount)))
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
        catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or TimeoutException or
            InvalidDataException or System.Text.Json.JsonException or HttpRequestException or Azure.RequestFailedException or
            Azure.Identity.AuthenticationFailedException or OperationCanceledException)
        { return Fail(RelayMessageTargetProblem.Unavailable); }
        var listed = rows.Where(row => row is not null && RelayTargetKeyStore.Account(row.Account) &&
                row.Host is not null && Wire.IsDeviceId(row.Host) &&
                IsSession(row.Session) && row.Session == session &&
                (host is null || string.Equals(row.Host, host, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var own = listed.Where(row => row.Account == account)
            .Select(row => row.Host.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
        return own.Count switch
        {
            1 => new(own[0], session, RelayMessageTargetProblem.None),
            > 1 => Fail(RelayMessageTargetProblem.Ambiguous),
            _ => Fail(listed.Count > 0 ? RelayMessageTargetProblem.OtherAccount : RelayMessageTargetProblem.Unknown)
        };
    }

    internal static bool IsSession(string? session) =>
        !string.IsNullOrWhiteSpace(session) && session.Length <= 256 && !session.Any(char.IsControl);

    static RelayMessageTargetResolution Fail(RelayMessageTargetProblem problem) => new(null, null, problem);
}
