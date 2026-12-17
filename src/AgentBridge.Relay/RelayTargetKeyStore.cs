using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Roster;
using Azure;
using Azure.Identity;

namespace AgentBridge.Relay;

public sealed record RelayTargetKey(string Account, string Generation, string Host, long KeyVersion,
    byte[] PublicKey, byte[] Signature);

public sealed class RelayKeyException(string code) : Exception("Relay target key: " + code)
{
    public string Code => code;
}

// Inert: the caller supplies the authenticated account/host and its current trusted roster.
// The caller must serialize roster mutation against each complete asynchronous operation.
// The record cannot approve a host, replace roster trust, or change a sealed capsule.
public sealed class RelayTargetKeyStore(IRosterStore store, ILogger<RelayTargetKeyStore> log,
    TimeProvider? clock = null)
{
    public static byte[] SigningBytes(RelayTargetKey record)
    {
        Shape(record);
        return Framing.F(Framing.Label("agent-bridge relay target key v1"), Framing.Utf8(record.Account),
            Framing.Utf8(record.Generation), Framing.Utf8(record.Host),
            Framing.Utf8(record.KeyVersion.ToString(CultureInfo.InvariantCulture)), record.PublicKey);
    }

    public Task<RelayTargetKey> PublishAsync(string account, string authenticatedHost, RosterVerifier roster,
        RelayTargetKey record, CancellationToken ct = default) => RunAsync(async token =>
        {
            Shape(record);
            record = record with { PublicKey = record.PublicKey.ToArray(), Signature = record.Signature?.ToArray() ?? [] };
            Verify(record, account, authenticatedHost, roster);
            var name = Name(account, authenticatedHost, roster.Generation);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(record);
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var (stored, prior) = await ReadAsync(name, account, authenticatedHost, roster, token);
                if (prior is not null)
                {
                    if (record.KeyVersion < prior.KeyVersion) { throw new RelayKeyException("version-rollback"); }
                    if (record.KeyVersion == prior.KeyVersion) { return prior; }
                }
                Verify(record, account, authenticatedHost, roster);
                if (await store.WriteAsync(name, bytes, stored?.ETag, token) is not null) { return record; }
            }
            throw new RelayKeyException("unavailable");
        }, ct);

    public Task<RelayTargetKey> LookupAsync(string account, string host, RosterVerifier roster,
        long? expectedVersion = null, CancellationToken ct = default) => RunAsync(async token =>
        {
            _ = Device(account, host, roster);
            if (expectedVersion is <= 0) { throw new RelayKeyException("record"); }
            var (_, record) = await ReadAsync(Name(account, host, roster.Generation), account, host, roster, token);
            if (record is null) { throw new RelayKeyException("key-unavailable"); }
            if (expectedVersion is { } version && version != record.KeyVersion) { throw new RelayKeyException("key-changed"); }
            return record;
        }, ct);

    async Task<(StoredRoster? Stored, RelayTargetKey? Record)> ReadAsync(string name, string account, string host,
        RosterVerifier roster, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var stored = await store.ReadAsync(name, ct);
        ct.ThrowIfCancellationRequested();
        if (stored is null) { return (null, null); }
        if (stored.Body.Length is 0 or > 2048) { throw new InvalidDataException(); }
        var record = JsonSerializer.Deserialize<RelayTargetKey>(stored.Body);
        if (record is null) { throw new InvalidDataException(); }
        Verify(record, account, host, roster);
        return (stored, record);
    }

    static void Verify(RelayTargetKey record, string account, string host, RosterVerifier roster)
    {
        Shape(record);
        if (record.Account != account) { throw new RelayKeyException("account-mismatch"); }
        if (record.Host != host) { throw new RelayKeyException("host-mismatch"); }
        if (record.Generation != roster.Generation) { throw new RelayKeyException("generation-mismatch"); }
        var device = Device(account, host, roster);
        // The capsule's persistent ECDH key defines its host id. A different point is
        // a different host, not a rotation that may silently preserve this address.
        if (!record.PublicKey.AsSpan().SequenceEqual(device.Dh) || Wire.DeviceId(record.PublicKey) != host)
        { throw new RelayKeyException("host-mismatch"); }
        if (record.Signature is null || P256.ReadDer(record.Signature) is not { } rs || !P256.IsLowS(rs.S))
        { throw new RelayKeyException("signature"); }
        try
        {
            if (!P256.Verify(device.HostSign!, SigningBytes(record), record.Signature))
            { throw new RelayKeyException("signature"); }
        }
        catch (CryptographicException) { throw new RelayKeyException("signature"); }
    }

    static DeviceDescriptor Device(string account, string host, RosterVerifier roster)
    {
        if (!Account(account) || !Id(host) || !Id(roster.Generation)) { throw new RelayKeyException("record"); }
        if (roster.Account != account) { throw new RelayKeyException("account-mismatch"); }
        return ApprovedHost(host, roster) ?? throw new RelayKeyException("device-unapproved");
    }

    // A served host whose hostSign key is a valid point that no other device also holds.
    internal static DeviceDescriptor? ApprovedHost(string host, RosterVerifier roster) =>
        roster.AcceptHostSign && roster.Serving.TryGetValue(host, out var add) && !roster.SignerKeyCollides(add) &&
        roster.State.Device(host) is { Kind: RosterKinds.Host, HostSign: not null } device &&
        P256.IsPoint(device.HostSign) ? device : null;

    static void Shape(RelayTargetKey record)
    {
        if (record is null || !Account(record.Account) || !Id(record.Host) || !Id(record.Generation) ||
            record.KeyVersion <= 0 || record.PublicKey is not { Length: 65 } || !P256.IsPoint(record.PublicKey))
        { throw new RelayKeyException("record"); }
        if (record.Signature is { Length: > 72 }) { throw new RelayKeyException("signature"); }
    }

    internal static bool Account(string? value) => value is { Length: > 0 and <= 20 } && value.All(c => c is >= '0' and <= '9') &&
        (value.Length == 1 || value[0] != '0');
    internal static bool Id(string? value) => Wire.IsDeviceId(value) && value == value!.ToLowerInvariant();
    static string Name(string account, string host, string generation) => "message-keys/v1/" +
        Convert.ToHexString(SHA256.HashData(Framing.F(Framing.Utf8(account), Framing.Utf8(generation), Framing.Utf8(host))));

    async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5), clock ?? TimeProvider.System);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            timeout.Token.ThrowIfCancellationRequested();
            // A storage provider need not observe cancellation; do not let it hold the caller.
            var result = await operation(timeout.Token).WaitAsync(timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (RelayKeyException e) { log.LogWarning("Relay target key refused: {Code}", e.Code); throw; }
        catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or InvalidDataException or JsonException or
            RequestFailedException or AuthenticationFailedException or HttpRequestException or OperationCanceledException or TimeoutException)
        {
            log.LogWarning("Relay target key storage unavailable");
            throw new RelayKeyException("unavailable");
        }
    }
}
