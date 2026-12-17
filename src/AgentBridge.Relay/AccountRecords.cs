using System.Buffers.Binary;
using System.Text.Json;
using Azure;
using Azure.Identity;

namespace AgentBridge.Relay;

public interface IRecordAdmission
{
    Task<bool> AdmitAsync(string accountId, string deviceId, CancellationToken ct);
}

public sealed class DenyRecordAdmission : IRecordAdmission
{
    public Task<bool> AdmitAsync(string accountId, string deviceId, CancellationToken ct) => Task.FromResult(false);
}

// Account records' admission: grantless before the device roster is enforced, approved person
// devices after (DeviceRoster.AdmitOwnerRecordsAsync).
public sealed class OwnerRecordAdmission(DeviceRoster roster) : IRecordAdmission
{
    public Task<bool> AdmitAsync(string accountId, string deviceId, CancellationToken ct) =>
        roster.AdmitOwnerRecordsAsync(accountId, deviceId, ct);
}

public sealed class AccountRecordService(IRosterStore? store, IRecordAdmission admission,
    ILogger<AccountRecordService> log, TimeProvider? time = null)
{
    public const int MaxBodyBytes = 65536;
    const int HeaderBytes = 24;
    readonly TimeProvider clock = time ?? TimeProvider.System;

    public sealed record Snapshot(long Version, int Size, DateTimeOffset Time, byte[] Body);
    public sealed record Result(string? Error, long Version = 0, Snapshot? Record = null);

    public async Task<object> HandleAsync(string accountId, string deviceId, bool person, JsonElement message, CancellationToken ct)
    {
        var put = message.GetProperty("t").GetString() == "records.put";
        var type = put ? "records.put-result" : "records.get-result";
        var request = message.TryGetProperty("request", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetInt64(out var n) ? n : 0;
        object Reply(Result result) => new
        {
            t = type, request, error = result.Error, version = result.Version,
            size = result.Record?.Size, time = result.Record?.Time, body = result.Record?.Body,
        };
        if (!person) { return Reply(new("needs-device-approval")); }
        if (!message.TryGetProperty("kind", out var k) || k.ValueKind != JsonValueKind.String
            || !message.TryGetProperty("id", out var i) || i.ValueKind != JsonValueKind.String) { return Reply(new("bad-request")); }
        var kind = k.GetString()!;
        var id = i.GetString()!;
        if (!put) { return Reply(await GetAsync(accountId, deviceId, kind, id, ct)); }
        if (!message.TryGetProperty("expectedVersion", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out var version)
            || !message.TryGetProperty("body", out var b) || b.ValueKind != JsonValueKind.String) { return Reply(new("bad-request")); }
        if (b.GetString()!.Length > 4 * ((MaxBodyBytes + 2) / 3)) { return Reply(new("too-large")); }
        if (!b.TryGetBytesFromBase64(out var body)) { return Reply(new("bad-request")); }
        return Reply(await PutAsync(accountId, deviceId, kind, id, version, body, ct));
    }

    public Task<Result> GetAsync(string accountId, string deviceId, string kind, string id, CancellationToken ct = default) =>
        RunAsync(accountId, deviceId, kind, id, 0, async (storage, name, token) =>
        {
            var snapshot = Decode(await storage.ReadAsync(name, token));
            return snapshot is null ? new("not-found") : new(null, snapshot.Version, snapshot);
        }, ct);

    public Task<Result> PutAsync(string accountId, string deviceId, string kind, string id,
        long expectedVersion, byte[] body, CancellationToken ct = default)
    {
        if (expectedVersion < 0) { return Task.FromResult(new Result("bad-request")); }
        if (body.Length > MaxBodyBytes) { return Task.FromResult(new Result("too-large")); }
        var payload = body.ToArray();
        return RunAsync(accountId, deviceId, kind, id, payload.Length, async (storage, name, token) =>
        {
            var stored = await storage.ReadAsync(name, token);
            var current = Decode(stored);
            var version = current?.Version ?? 0;
            if (version != expectedVersion) { return new("conflict", version); }
            if (version == long.MaxValue) { return Unavailable(payload.Length); }
            var next = version + 1;
            var bytes = Encode(next, payload, clock.GetUtcNow());
            if (await storage.WriteAsync(name, bytes, stored?.ETag, token) is not null)
            {
                log.LogDebug("Account record stored ({Bytes} bytes)", payload.Length);
                return new(null, next);
            }
            // ETag CAS, not an in-process lock, arbitrates across relay replicas.
            var winner = Decode(await storage.ReadAsync(name, token));
            return new("conflict", winner?.Version ?? 0);
        }, ct);
    }

    async Task<Result> RunAsync(string accountId, string deviceId, string kind, string id, int bytes,
        Func<IRosterStore, string, CancellationToken, Task<Result>> operation, CancellationToken ct)
    {
        if (!ValidName(accountId, kind, id) || string.IsNullOrEmpty(deviceId)) { return new("bad-request"); }
        ct.ThrowIfCancellationRequested();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            if (!await admission.AdmitAsync(accountId, deviceId, timeout.Token)) { return new("needs-device-approval"); }
            if (store is null) { return Unavailable(bytes); }
            return await operation(store, $"records/{accountId}/{kind}/{id}", timeout.Token);
        }
        catch (Exception e) when (!ct.IsCancellationRequested &&
            e is IOException or InvalidDataException or RequestFailedException or AuthenticationFailedException or HttpRequestException or OperationCanceledException or TimeoutException)
        {
            // Storage exception text can contain account names or URLs.
            return Unavailable(bytes);
        }
    }

    Result Unavailable(int bytes)
    {
        log.LogWarning("Account record operation unavailable ({Bytes} bytes)", bytes);
        return new("unavailable");
    }

    static bool ValidName(string account, string kind, string id) =>
        account is { Length: > 0 and <= 20 } && account.All(c => c is >= '0' and <= '9') &&
        kind is "order" or "marker" or "keywrap" or "manifest" or "fleet" &&
        id is { Length: > 0 and <= 32 } && id.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    static byte[] Encode(long version, byte[] body, DateTimeOffset at)
    {
        var bytes = new byte[HeaderBytes + body.Length];
        "ABR1"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(4), version);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(12), body.Length);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(16), at.ToUnixTimeMilliseconds());
        body.CopyTo(bytes, HeaderBytes);
        return bytes;
    }

    static Snapshot? Decode(StoredRoster? stored)
    {
        if (stored is null) { return null; }
        var bytes = stored.Body.AsSpan();
        if (bytes.Length < HeaderBytes || !bytes[..4].SequenceEqual("ABR1"u8)) { throw new InvalidDataException(); }
        var version = BinaryPrimitives.ReadInt64BigEndian(bytes[4..]);
        var size = BinaryPrimitives.ReadInt32BigEndian(bytes[12..]);
        var milliseconds = BinaryPrimitives.ReadInt64BigEndian(bytes[16..]);
        if (version <= 0 || size < 0 || size > MaxBodyBytes || bytes.Length != HeaderBytes + size ||
            milliseconds < DateTimeOffset.MinValue.ToUnixTimeMilliseconds() || milliseconds > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
        {
            throw new InvalidDataException();
        }
        return new(version, size, DateTimeOffset.FromUnixTimeMilliseconds(milliseconds), bytes[HeaderBytes..].ToArray());
    }
}
