using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AgentBridge.Roster;

namespace AgentBridge.App.Core;

// The relay's account records outcome: Error is null, "not-found", "conflict" or a refusal.
public sealed record RecordResult(string? Error, long Version, byte[]? Body);

public interface IAccountRecords
{
    Task<RecordResult> GetAsync(string kind, string id);
    Task<RecordResult> PutAsync(string kind, string id, long expectedVersion, byte[] body);
}

// This device's private key-value store; it never roams.
public interface IKeyValueStore
{
    Task<byte[]?> GetAsync(string key);
    Task PutAsync(string key, byte[] value);
    Task DeleteAsync(string key);
    // What a keyring pass is serialized on: every adapter over the same persisted storage returns
    // the same value (by reference, or equal strings).
    object Scope => this;
}

// The device key as its public point and raw ECDH (P256KeyPair.Dh), so a key the TPM keeps serves as well.
public sealed record AccountKeyringIdentity(string DeviceId, byte[] Point, Func<byte[], byte[]> Agree)
{
    public AccountKeyringIdentity(string deviceId, ECDiffieHellman key) : this(deviceId, PointOf(key), peer => AccountKey.Agree(key, peer)) { }
    // A key it cannot read (another curve, or disposed) has no point, so its pulls are Unavailable("identity").
    static byte[] PointOf(ECDiffieHellman key)
    {
        try { return AccountKey.PublicPoint(key); }
        catch (Exception e) when (e is AccountKeyException or CryptographicException or ObjectDisposedException) { return []; }
    }
}
public sealed record AccountEpochKey(byte[] EpochKey, string Epoch);
public enum AccountKeyringState { Ready, Waiting, Unavailable }
public sealed record AccountKeyringPull(AccountKeyringState State, AccountEpochKey? Key = null, string? Reason = null);
public sealed record P1Pending(string Id, string Dh);
public sealed record P1Manifest(string Account, string Epoch, string Commitment,
    IReadOnlyList<string> Holders, IReadOnlyList<P1Pending> Pending, int Dropped = 0);

// The account key's Phase 1 grantless keying (account-key.md §6), ported from
// pwa/js/account-keyring.js. Trust is the relay's same-account person admission.
public sealed class AccountKeyring(IAccountRecords records, AccountKeyringIdentity identity, string account, IKeyValueStore store)
{
    public const string ManifestKind = "manifest", KeywrapKind = "keywrap", ManifestId = "p1";
    public const int MaxHolders = 64, MaxPending = 16;
    public static readonly string Generation = new('0', 32);
    static byte[] Label(string name) => Framing.Label($"agent-bridge account p1 {name} v1");

    // The kept value is the 16-byte epoch followed by the 32-byte epoch key; a create's candidate,
    // stored before its manifest is published, has a trailing 0x01 until the manifest is seen.
    public static string StoreKey(string account) => $"account-key-p1:{account}";

    public static string AddHash(byte[] dh) => Codec.Hex(SHA256.HashData(Framing.F(Label("add"), dh)));

    // Only the fields that never change, so moving an id from pending to holders needs no rewrap.
    public static string ManifestHash(P1Manifest m) => Codec.Hex(SHA256.HashData(Framing.F(Label("manifest"),
        Framing.Utf8(m.Account), Convert.FromHexString(m.Epoch), Codec.FromBase64Url(m.Commitment, 32, "commitment"))));

    public static byte[] EncodeManifest(P1Manifest m) => Encoding.UTF8.GetBytes(OrderRecord.Canonical(new JsonObject
    {
        ["v"] = "p1", ["account"] = m.Account, ["epoch"] = m.Epoch, ["commitment"] = m.Commitment,
        ["holders"] = new JsonArray([.. m.Holders.Select(h => (JsonNode?)JsonValue.Create(h))]),
        ["pending"] = new JsonArray([.. m.Pending.Select(p => (JsonNode?)new JsonObject { ["id"] = p.Id, ["dh"] = p.Dh })]),
    }));

    static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static string Keys(JsonObject o) => string.Join(",", o.Select(p => p.Key).Order(StringComparer.Ordinal));

    // The manifest as stored, or null if it is not one this account can use. A pending entry whose
    // point is not its id's is dropped, not fatal: holders drop it on their next pass (§6 Flow 3).
    public static P1Manifest? ReadManifest(byte[]? bytes, string account)
    {
        if (bytes is null) return null;
        try
        {
            var text = new UTF8Encoding(false, true).GetString(bytes);
            if (OrderRecord.ParseKeeping(bytes) is not JsonObject v || Keys(v) != "account,commitment,epoch,holders,pending,v") return null;
            if (Text(v["v"]) != "p1" || Text(v["account"]) != account || Text(v["epoch"]) is not { } epoch || !Codec.IsId(epoch)) return null;
            if (Text(v["commitment"]) is not { } commitment || !Codec.TryBase64Url(commitment, out var c) || c.Length != 32) return null;
            if (v["holders"] is not JsonArray h || h.Count is < 1 or > MaxHolders) return null;
            var holders = h.Select(Text).ToList();
            if (holders.Any(id => id is null || !Codec.IsId(id)) || holders.Distinct().Count() != holders.Count) return null;
            if (v["pending"] is not JsonArray pending || pending.Count > MaxPending) return null;
            if (!pending.All(p => p is JsonObject o && Keys(o) == "dh,id")) return null;
            if (OrderRecord.Canonical(v) != text) return null;
            var valid = new List<P1Pending>();
            foreach (var p in pending)
            {
                if (Text(p!["id"]) is not { } id || !Codec.IsId(id) || holders.Contains(id) || valid.Any(q => q.Id == id)) continue;
                if (Text(p["dh"]) is not { } dh || !Codec.TryBase64Url(dh, out var point) || point.Length != 65
                    || !P256.IsPoint(point) || Codec.Hex(SHA256.HashData(point).AsSpan(0, 16)) != id) continue;
                valid.Add(new(id, dh));
            }
            return new(account, epoch, commitment, holders!, valid, pending.Count - valid.Count);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or FormatException
            or System.Text.Json.JsonException or DecoderFallbackException or OrderRecordException) { return null; }
    }

    byte[] Point => identity.Point;
    string Me => identity.DeviceId;
    static AccountKeyringPull Unavailable(string reason) => new(AccountKeyringState.Unavailable, Reason: reason);
    AccountKeyWrapContext Context(P1Manifest m, string recipient, string add, string hash) =>
        new(account, Generation, m.Epoch, recipient, add, hash);

    // One pass at a time per store scope and account, whichever adapter reached it: overlapping
    // creates would each stage a candidate, and the later one would overwrite a key the relay may
    // already have committed. The scope is held weakly and each account's gate is counted out when
    // its last pass ends, so neither dropped stores nor switched accounts accumulate. A string scope is
    // matched by value (equal paths from separate adapters share a gate) and counted out the same way.
    static readonly ConditionalWeakTable<object, Dictionary<string, Gate>> gates = new();
    static readonly Dictionary<(string Scope, string Account), Gate> named = [];
    sealed class Gate { public readonly SemaphoreSlim Lock = new(1, 1); public int Users; }

    internal static int GatesHeld(object scope)
    {
        if (scope is string s) { lock (named) return named.Keys.Count(k => k.Scope == s); }
        if (!gates.TryGetValue(scope, out var map)) return 0;
        lock (map) return map.Count;
    }

    static (Gate Gate, Action Leave) Enter(object scope, string account)
    {
        if (scope is string s)
        {
            var key = (s, account);
            Gate g;
            lock (named)
            {
                if (!named.TryGetValue(key, out g!)) named[key] = g = new();
                g.Users++;
            }
            return (g, () => { lock (named) { if (--g.Users == 0) named.Remove(key); } });
        }
        var map = gates.GetValue(scope, _ => []);
        Gate gate;
        lock (map)
        {
            if (!map.TryGetValue(account, out gate!)) map[account] = gate = new();
            gate.Users++;
        }
        return (gate, () => { lock (map) { if (--gate.Users == 0) map.Remove(account); } });
    }

    // One pass: Ready with the key, Waiting for a device no holder has wrapped to yet, or Unavailable.
    // An identity whose device id is not its key's, or that cannot agree a key (public only), publishes nothing.
    public async Task<AccountKeyringPull> PullAsync()
    {
        try
        {
            if (Codec.Hex(SHA256.HashData(Point).AsSpan(0, 16)) != Me) return Unavailable("identity");
            CryptographicOperations.ZeroMemory(identity.Agree(Point));
        }
        catch (Exception e) when (e is AccountKeyException or CryptographicException or ObjectDisposedException) { return Unavailable("identity"); }
        var (gate, leave) = Enter(store.Scope, account);
        try
        {
            await gate.Lock.WaitAsync();
            try { return await PassAsync(); }
            finally { gate.Lock.Release(); }
        }
        finally { leave(); }
    }

    async Task<AccountKeyringPull> PassAsync()
    {
        var got = await records.GetAsync(ManifestKind, ManifestId);
        if (got.Error == "not-found") return await CreateAsync();
        if (got.Error is not null) return Unavailable(got.Error);
        if (ReadManifest(got.Body, account) is not { } m) return Unavailable("manifest");
        var hash = ManifestHash(m);
        var listed = m.Holders.Contains(Me) || m.Pending.Any(p => p.Id == Me);
        var key = await KeptAsync(m);
        if (key is null && listed)
        {
            var (unwrapped, error) = await UnwrapAsync(m, hash);
            if (error is not null) return Unavailable(error);
            if ((key = unwrapped) is not null) selfWrapped = m.Epoch;
        }
        if (key is null)
        {
            if (!listed && await AskAsync(m, got.Version) is { } refused) return Unavailable(refused);
            return new(AccountKeyringState.Waiting);
        }
        if (m.Pending.Any(p => p.Id == Me) && m.Holders.Count < MaxHolders)
        {
            // A wrap reached this device but the holder's manifest update did not (§6 Flow 3): its key
            // checked out against the commitment, so it moves itself into holders. A conflict leaves it
            // pending until a later pull retries.
            var promoted = m with { Holders = [.. m.Holders, Me], Pending = [.. m.Pending.Where(p => p.Id != Me)], Dropped = 0 };
            var put = await records.PutAsync(ManifestKind, ManifestId, got.Version, EncodeManifest(promoted));
            if (put.Error is null) (m, got) = (promoted, got with { Version = put.Version });
        }
        if (m.Holders.Contains(Me) && selfWrapped != m.Epoch && await EnsureSelfWrapAsync(m, hash, key.EpochKey)) selfWrapped = m.Epoch;
        if (m.Holders.Contains(Me) && (m.Pending.Count > 0 || m.Dropped > 0)) await ServeAsync(m, hash, got.Version, key.EpochKey);
        return new(AccountKeyringState.Ready, key);
    }

    // The epoch whose own wrap this instance has seen in place; a later pull repairs a missing one (§4).
    string? selfWrapped;

    // Until this device's own wrap is confirmed, its kept key may be the account's only copy.
    public string? SelfWrapped => selfWrapped;

    Task Keep(string epoch, byte[] epochKey, bool staged = false) =>
        store.PutAsync(StoreKey(account), [.. Convert.FromHexString(epoch), .. epochKey, .. (staged ? new byte[] { 1 } : [])]);

    // A kept key counts only for the manifest's epoch and commitment; any other is stale and goes.
    // A staged candidate that matches is this device's own create that landed, so it is kept for good.
    async Task<AccountEpochKey?> KeptAsync(P1Manifest m)
    {
        if (await store.GetAsync(StoreKey(account)) is not { } kept) return null;
        var staged = kept.Length == 49 && kept[48] == 1;
        if ((kept.Length == 48 || staged) && Codec.Hex(kept.AsSpan(0, 16)) == m.Epoch
            && Codec.Base64Url(AccountKey.KeyCommitment(kept[16..48], new(account, Generation, m.Epoch))) == m.Commitment)
        {
            if (staged) await Keep(m.Epoch, kept[16..48]);
            return new(kept[16..48], m.Epoch);
        }
        await store.DeleteAsync(StoreKey(account));
        return null;
    }

    async Task<bool> EnsureSelfWrapAsync(P1Manifest m, string hash, byte[] epochKey)
    {
        var wrap = await records.GetAsync(KeywrapKind, Me);
        if (wrap.Error is null && wrap.Body?.Length == 163)
        {
            try
            {
                if (AccountKey.UnwrapEpochKey(Point, identity.Agree, Context(m, Me, AddHash(Point), hash),
                    wrap.Body, Codec.FromBase64Url(m.Commitment, 32, "commitment")).AsSpan().SequenceEqual(epochKey)) return true;
            }
            catch (Exception e) when (e is AccountKeyException or CryptographicException) { }
        }
        return await WrapToAsync(m, hash, epochKey, new(Me, Codec.Base64Url(Point))) == WrapOutcome.Wrapped;
    }

    // A wrap the relay refused to read is that error; a missing or unusable one is no key yet.
    async Task<(AccountEpochKey? Key, string? Error)> UnwrapAsync(P1Manifest m, string hash)
    {
        var wrap = await records.GetAsync(KeywrapKind, Me);
        if (wrap.Error is not null and not "not-found") return (null, wrap.Error);
        if (wrap.Body?.Length != 163) return (null, null);
        try
        {
            var epochKey = AccountKey.UnwrapEpochKey(Point, identity.Agree, Context(m, Me, AddHash(Point), hash),
                wrap.Body, Codec.FromBase64Url(m.Commitment, 32, "commitment"));
            await Keep(m.Epoch, epochKey);
            return (new(epochKey, m.Epoch), null);
        }
        catch (Exception e) when (e is AccountKeyException or CryptographicException) { return (null, null); }
    }

    async Task<AccountKeyringPull> CreateAsync()
    {
        // A candidate staged by an earlier create whose put may not have landed is retried as is,
        // so a manifest the relay committed without replying never names a key this device lost.
        byte[] epochKey; string epoch;
        if (await store.GetAsync(StoreKey(account)) is { Length: 49 } staged && staged[48] == 1)
            (epoch, epochKey) = (Codec.Hex(staged.AsSpan(0, 16)), staged[16..48]);
        else
        {
            (epoch, epochKey) = (Codec.Hex(RandomNumberGenerator.GetBytes(16)), RandomNumberGenerator.GetBytes(32));
            await Keep(epoch, epochKey, staged: true);
        }
        var commitment = Codec.Base64Url(AccountKey.KeyCommitment(epochKey, new(account, Generation, epoch)));
        var m = new P1Manifest(account, epoch, commitment, [Me], []);
        var put = await records.PutAsync(ManifestKind, ManifestId, 0, EncodeManifest(m));
        // Another device created it, or this one's earlier put landed: the next pass keeps or drops the candidate.
        if (put.Error == "conflict") return await PassAsync();
        if (put.Error is not null) return Unavailable(put.Error);
        await Keep(epoch, epochKey);
        // Its own wrap (§4), so it can recover the key if this device's storage is cleared.
        if (await WrapToAsync(m, ManifestHash(m), epochKey, new(Me, Codec.Base64Url(Point))) == WrapOutcome.Wrapped) selfWrapped = epoch;
        return new(AccountKeyringState.Ready, new(epochKey, epoch));
    }

    // The relay's refusal, or null. A conflict means another device changed it; the next pass reads it again.
    async Task<string?> AskAsync(P1Manifest m, long version)
    {
        if (m.Pending.Count >= MaxPending || m.Holders.Count >= MaxHolders) return null;
        var put = await records.PutAsync(ManifestKind, ManifestId, version,
            EncodeManifest(m with { Pending = [.. m.Pending, new(Me, Codec.Base64Url(Point))] }));
        return put.Error is null or "conflict" ? null : put.Error;
    }

    enum WrapOutcome { Wrapped, Refused, Retry }

    // Refused means no retry can succeed: the wrap can't be built, or the relay rejects it as malformed.
    async Task<WrapOutcome> WrapToAsync(P1Manifest m, string hash, byte[] epochKey, P1Pending to)
    {
        byte[] wrapped;
        try
        {
            var point = Codec.FromBase64Url(to.Dh, 65, "dh");
            wrapped = AccountKey.WrapEpochKey(epochKey, Context(m, to.Id, AddHash(point), hash), point);
        }
        catch (Exception e) when (e is AccountKeyException or CryptographicException or RosterFormatException) { return WrapOutcome.Refused; }
        var current = await records.GetAsync(KeywrapKind, to.Id);
        if (current.Error is not null && current.Error != "not-found") return WrapOutcome.Retry;
        return (await records.PutAsync(KeywrapKind, to.Id, current.Error is null ? current.Version : 0, wrapped)).Error switch
        {
            null => WrapOutcome.Wrapped,
            "bad-request" or "too-large" => WrapOutcome.Refused,
            _ => WrapOutcome.Retry,
        };
    }

    // Wraps to every pending device, then moves those it wrapped to into holders and drops those
    // the relay refused (§6 Flow 3).
    async Task ServeAsync(P1Manifest m, string hash, long version, byte[] epochKey)
    {
        var moved = new List<string>();
        var refused = new List<string>();
        foreach (var p in m.Pending)
        {
            if (m.Holders.Count + moved.Count >= MaxHolders) break;
            // Phase 2 hook: require p.Id's ACTIVE roster admission here before wrapping (account-key.md §6).
            switch (await WrapToAsync(m, hash, epochKey, p))
            {
                case WrapOutcome.Wrapped: moved.Add(p.Id); break;
                case WrapOutcome.Refused: refused.Add(p.Id); break;
            }
        }
        if (moved.Count == 0 && refused.Count == 0 && m.Dropped == 0) return;
        await records.PutAsync(ManifestKind, ManifestId, version, EncodeManifest(m with
        {
            Holders = [.. m.Holders, .. moved], Pending = [.. m.Pending.Where(p => !moved.Contains(p.Id) && !refused.Contains(p.Id))],
        }));
    }
}
