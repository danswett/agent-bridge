using System.Security.Cryptography;

namespace AgentBridge.Relay;

// Signs APNs provider tokens. Deployment supplies the key; it never reaches a host, app or log.
public interface IApnsSigner
{
    string TeamId { get; }
    string KeyId { get; }
    // ES256 over the data, as the 64-byte IEEE P1363 r||s a JWS needs.
    byte[] Sign(byte[] data);
}

public sealed class EcdsaApnsSigner(string teamId, string keyId, ECDsa key) : IApnsSigner
{
    public string TeamId { get; } = teamId;
    public string KeyId { get; } = keyId;
    public byte[] Sign(byte[] data) => key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
}

public sealed record ApnsNotice(string? CollapseId = null, int Priority = 10, DateTimeOffset? Expires = null);

public sealed record ApnsDelivery(string Status, string Reason, DateTimeOffset? Unregistered = null)
{
    public const string Accepted = "accepted", Transient = "transient", InvalidRegistration = "invalid-registration",
        Configuration = "configuration", Rejected = "rejected";
}

// APNs provider transport (design ios-push-path.md A4).
public sealed class ApnsTransport(HttpClient http, IApnsSigner? signer, TimeProvider? clock = null)
{
    readonly HttpClient http = http;
    readonly IApnsSigner? signer = signer;
    readonly TimeProvider clock = clock ?? TimeProvider.System;

    public Task<ApnsDelivery> SendAsync(ApnsPrepared request, ApnsNotice? notice = null, CancellationToken cancel = default) =>
        Task.FromResult(new ApnsDelivery(ApnsDelivery.Configuration, "not built"));
}
