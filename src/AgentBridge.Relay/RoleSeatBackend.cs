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
    // The launch index's scope key (launchIndexV1), derived from TokenKey like the partitions; null leaves the index off.
    internal byte[]? LaunchScopeKey { get; }

    public RoleSeatBackend(RelayOptions options)
    {
        Store = Create(options);
        LaunchScopeKey = Store is not null && options.RoleSeats.LaunchIndex
            ? HMACSHA256.HashData(Convert.FromBase64String(options.TokenKey!), "agent-bridge launch index scope v1"u8) : null;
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
