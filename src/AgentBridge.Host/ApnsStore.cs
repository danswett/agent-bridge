using AgentBridge.Transport;

namespace AgentBridge.Host;

public sealed record ApnsRegistration(string Device, string Name, string Target, string Token, string KeyId, string P256dh, string Auth,
    DateTimeOffset Since, TrustedPeerLease? Grant = null, long Generation = 0);

public sealed class ApnsStore
{
    public static ApnsStore Load(string? path, string? account, Action<string>? log = null) => new();
    public string? Account => null;
    public IReadOnlyList<ApnsRegistration> All => [];
    public ApnsRegistration Put(ApnsRegistration r) => throw new NotImplementedException();
    public bool RemoveIfGeneration(string device, string target, long generation) => throw new NotImplementedException();
}