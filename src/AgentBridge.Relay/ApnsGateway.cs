using System.Collections.Concurrent;
using System.Text.Json;

namespace AgentBridge.Relay;

// A deployment-controlled APNs target: the bundle topic and environment a target name maps to.
public sealed class ApnsTarget
{
    public string Topic { get; set; } = "";
    public bool Production { get; set; }
}

public sealed record ApnsPrepared(Uri Origin, string Topic, string Token, byte[] Body);

public sealed record ApnsOutcome(string Status, string? Error = null, ApnsPrepared? Request = null)
{
    public const string Ready = "ready", Configuration = "configuration", Invalid = "invalid", TooLarge = "too-large", RateLimited = "rate-limited";
}

// The APNs boundary (design ios-push-path.md A3): it validates a host's native frame and builds the
// exact APNs request. Transport and provider tokens are A4.
public sealed class ApnsGateway(RelayOptions options, TimeProvider? clock = null)
{
    const int MaxBody = 4096;
    static readonly Uri Sandbox = new("https://api.sandbox.push.apple.com/");
    static readonly Uri Production = new("https://api.push.apple.com/");
    static readonly string[] Fields = ["keyId", "record", "target", "token"];

    readonly RelayOptions options = options;
    readonly TimeProvider clock = clock ?? TimeProvider.System;
    readonly ConcurrentDictionary<string, Queue<long>> recent = new(StringComparer.Ordinal);

    public ApnsOutcome Prepare(string accountId, string hostId, JsonElement frame)
    {
        if (options.ApnsTargets.Count == 0) { return new(ApnsOutcome.Configuration, "no APNs targets are configured"); }
        if (Shape(frame) is not var (target, token, keyId, record)) { return new(ApnsOutcome.Invalid, "malformed native push"); }
        if (!options.ApnsTargets.TryGetValue(target, out var configured) || configured.Topic.Length == 0)
        {
            return new(ApnsOutcome.Invalid, "unknown target");
        }

        // Only generic words leave the relay in the clear; the notice itself is the host-encrypted record.
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            aps = new Dictionary<string, object>
            {
                ["alert"] = new { title = "Agent Bridge", body = "New activity" },
                ["mutable-content"] = 1,
            },
            keyId,
            record,
        });
        if (body.Length > MaxBody) { return new(ApnsOutcome.TooLarge, $"notice is {body.Length} bytes; APNs allows {MaxBody}"); }
        if (!WithinRate(accountId, hostId)) { return new(ApnsOutcome.RateLimited, "rate-limited"); }
        return new(ApnsOutcome.Ready, Request: new(configured.Production ? Production : Sandbox, configured.Topic, token, body));
    }

    static (string, string, string, string)? Shape(JsonElement frame)
    {
        if (frame.ValueKind != JsonValueKind.Object) { return null; }
        var names = frame.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
        if (!names.SequenceEqual(Fields) || frame.EnumerateObject().Any(p => p.Value.ValueKind != JsonValueKind.String)) { return null; }
        var target = frame.GetProperty("target").GetString()!;
        var token = frame.GetProperty("token").GetString()!;
        var keyId = frame.GetProperty("keyId").GetString()!;
        var record = frame.GetProperty("record").GetString()!;
        // The same rules as the host's A1 registration (ApnsPush.cs).
        if (target.Length is 0 or > 64 || !char.IsAsciiLetterLower(target[0]) || !target.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')) { return null; }
        if (token.Length is 0 or > 1024 || token.Length % 2 != 0 || !token.All(char.IsAsciiHexDigit)) { return null; }
        if (keyId.Length != 43 || !IsBase64Url(keyId)) { return null; }
        if (record.Length == 0 || record.Length % 4 == 1 || !IsBase64Url(record)) { return null; }
        return (target, token, keyId, record);
    }

    static bool IsBase64Url(string s) => s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    // Both budgets are checked before either is spent, so a refusal costs nothing.
    bool WithinRate(string accountId, string hostId)
    {
        var account = recent.GetOrAdd("a\n" + accountId, _ => new Queue<long>());
        var host = recent.GetOrAdd("h\n" + accountId + "\n" + hostId, _ => new Queue<long>());
        lock (account)
        {
            lock (host)
            {
                // Monotonic timestamps, so a wall-clock correction can't refill or freeze a window.
                var now = clock.GetTimestamp();
                foreach (var q in new[] { account, host }) { while (q.Count > 0 && clock.GetElapsedTime(q.Peek(), now) > TimeSpan.FromMinutes(1)) { q.Dequeue(); } }
                if (account.Count >= options.MaxApnsPerMinute || host.Count >= options.MaxApnsPerHostPerMinute) { return false; }
                account.Enqueue(now);
                host.Enqueue(now);
                return true;
            }
        }
    }
}
