using System.Security.Cryptography;
using AgentBridge.Roster;

namespace AgentBridge.Relay;

public sealed class RelayComposedMessage
{
    readonly byte[] capsule, bodyHash;
    internal RelayComposedMessage(DurableMessageBinding binding, long keyVersion, DateTimeOffset composedAt,
        byte[] capsule, byte[] bodyHash)
    {
        Binding = binding; KeyVersion = keyVersion; ComposedAt = composedAt;
        this.capsule = capsule; this.bodyHash = bodyHash;
    }
    public DurableMessageBinding Binding { get; }
    public long KeyVersion { get; }
    public DateTimeOffset ComposedAt { get; }
    public byte[] Capsule => capsule.ToArray();
    internal bool Matches(DurableMessageBinding binding, byte[] hash) =>
        Binding == binding && CryptographicOperations.FixedTimeEquals(bodyHash, hash);
}

// Inert sender-only composition, not admission. The caller supplies authenticated routing
// and serializes trusted-roster mutation across the complete operation, as the key store requires.
public sealed class RelayMessageComposer(RelayTargetKeyStore keys, TimeProvider clock)
{
    public async Task<RelayComposedMessage> ComposeAsync(string authenticatedAccount, string targetHost,
        RosterVerifier roster, DurableMessageBinding binding, ReadOnlyMemory<byte> message,
        long? expectedVersion = null, RelayComposedMessage? original = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (binding is null || binding.Account != authenticatedAccount || binding.TargetHost != targetHost)
        { throw new CapsuleException("binding"); }
        if (message.Length is < 1 or > DurableMessageCapsule.MaxPlaintextBytes) { throw new CapsuleException("size"); }
        var body = message.ToArray();
        try
        {
            var hash = SHA256.HashData(body);
            ct.ThrowIfCancellationRequested();
            // Retries retain the original ciphertext even after acceptance/key changes. This
            // is not a new key lookup or authority check; admission remains a separate cut.
            if (original is not null)
            {
                if (!original.Matches(binding, hash)) { throw new CapsuleException("binding"); }
                if (expectedVersion is { } version && version != original.KeyVersion)
                { throw new CapsuleException("key-unavailable"); }
                return original;
            }
            RelayTargetKey target;
            try { target = await keys.LookupAsync(authenticatedAccount, targetHost, roster, expectedVersion, ct); }
            catch (RelayKeyException) { throw new CapsuleException("key-unavailable"); }
            ct.ThrowIfCancellationRequested();
            byte[] capsule;
            try { capsule = DurableMessageCapsule.Seal(body, binding, target.PublicKey); }
            catch (CapsuleException e) when (e.Code is "key-unavailable" or "key-changed")
            { throw new CapsuleException("key-unavailable"); }
            return new(binding, target.KeyVersion, clock.GetUtcNow(), capsule, hash);
        }
        finally { CryptographicOperations.ZeroMemory(body); }
    }
}
