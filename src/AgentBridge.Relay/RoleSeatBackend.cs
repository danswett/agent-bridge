using System.Security.Cryptography;
using Azure.Core;
using Azure.Identity;

namespace AgentBridge.Relay;

// The durable seat store behind roleSeatsV1, made once at start so a misconfiguration fails then, not at the first message.
// Off (no store) unless Relay:RoleSeats:Enabled. Partitions are an HMAC of the account under a key derived from TokenKey, so
// they survive restarts and agree across replicas; without a TokenKey the relay refuses to start with seats on.
public sealed class RoleSeatBackend
{
    internal TableRoleSeatStore? Store { get; }
    // Review records (review-records.md), their own table and fence; null unless Relay:ReviewRecords:Enabled.
    internal TableReviewRecordStore? Reviews { get; }
    // The seat IDs of the roles whose active holder reads every family (ReadAllRoles); none when the setting is empty or malformed.
    internal IReadOnlyList<string> ReviewReadAllSeats { get; } = [];
    // The launch index's scope key (launchIndexV1), derived from TokenKey like the partitions; null leaves the index off.
    internal byte[]? LaunchScopeKey { get; }

    public RoleSeatBackend(RelayOptions options)
    {
        Store = Create(options);
        Reviews = CreateReviews(options);
        // The account kill is the seat fence's; it is mirrored onto the review fence before a kill or unkill completes.
        if (Store is { } seats && Reviews is { } reviews) { seats.AuthorityChanged = (account, ct) => MirrorAsync(seats, reviews, account, ct); }
        LaunchScopeKey = Store is not null && options.RoleSeats.LaunchIndex
            ? HMACSHA256.HashData(Convert.FromBase64String(options.TokenKey!), "agent-bridge launch index scope v1"u8) : null;
        var roles = (options.ReviewRecords.ReadAllRoles ?? "chief,quality").Split(',', StringSplitOptions.TrimEntries);
        ReviewReadAllSeats = roles.All(r => AgentBridge.Protocol.LaunchProtocol.IsRole(r)) ? [.. roles.Select(RoleSeatIdOf).Distinct()] : [];
        LaunchScopeKey = Store is not null && options.RoleSeats.LaunchIndex
            ? HMACSHA256.HashData(Convert.FromBase64String(options.TokenKey!), "agent-bridge launch index scope v1"u8) : null;
    }

    // The seat ID of a catalog role, exactly as the host's RoleSeatId computes it (a version-4 UUID from SHA-256 of the name).
    internal static string RoleSeatIdOf(string roleName)
    {
        var bytes = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("agent-bridge role seat v1\n" + roleName.Trim().ToLowerInvariant()))[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true).ToString("D");
    }

    internal static async Task<bool> MirrorAsync(TableRoleSeatStore seats, TableReviewRecordStore reviews, string account, CancellationToken ct) =>
        await seats.AuthorityStateAsync(account, ct) is { } state && await reviews.MirrorAuthorityAsync(account, state.Killed, state.Version, ct);

    static TableReviewRecordStore? CreateReviews(RelayOptions o)
    {
        var reviews = o.ReviewRecords;
        if (!reviews.Enabled) { return null; }
        // The account kill lives on the seat fence; review writes honour it, so they need it.
        if (!o.RoleSeats.Enabled) { throw new InvalidOperationException("Relay:ReviewRecords needs Relay:RoleSeats: review writes are fenced by the account kill on its fence"); }
        var key = string.IsNullOrEmpty(o.TokenKey)
            ? throw new InvalidOperationException("Relay:TokenKey is required for review records: their table partitions are keyed by it")
            : Convert.FromBase64String(o.TokenKey);
        var table = reviews.Table ?? new AzureSessionLogTable(
            new Uri(reviews.TableEndpoint ?? throw new InvalidOperationException("Relay:ReviewRecords:TableEndpoint is required when review records are enabled")),
            reviews.TableName, Credential(reviews.ManagedIdentityClientId));
        return new TableReviewRecordStore(new RoleSeatFence(table, HMACSHA256.HashData(key, "agent-bridge review records partition v1"u8)) { RefuseKilled = true });
    }

    static TableRoleSeatStore? Create(RelayOptions o)
    {
        var seats = o.RoleSeats;
        if (!seats.Enabled) { return null; }
        var key = string.IsNullOrEmpty(o.TokenKey)
            ? throw new InvalidOperationException("Relay:TokenKey is required for role seats: their table partitions are keyed by it")
            : Convert.FromBase64String(o.TokenKey);
        var partitionKey = HMACSHA256.HashData(key, "agent-bridge role seats partition v1"u8);
        var table = seats.Table ?? new AzureSessionLogTable(
            new Uri(seats.TableEndpoint ?? throw new InvalidOperationException("Relay:RoleSeats:TableEndpoint is required when role seats are enabled")),
            seats.TableName, Credential(seats.ManagedIdentityClientId));
        return new TableRoleSeatStore(new RoleSeatFence(table, partitionKey));
    }

    static TokenCredential Credential(string? clientId) => string.IsNullOrEmpty(clientId)
        ? new DefaultAzureCredential()
        : new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(clientId));
}
