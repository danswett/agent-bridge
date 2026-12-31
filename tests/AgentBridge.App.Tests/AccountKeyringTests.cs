using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AgentBridge.App.Core;
using AgentBridge.Roster;
using Xunit;

public sealed class AccountKeyringTests
{
    const string Account = "12345";

    sealed class Records : IAccountRecords
    {
        public readonly Dictionary<string, (long Version, byte[] Body)> Rows = [];
        public Func<string, string, RecordResult?>? Intercept;
        // Put outcomes to report instead, in order; Committed: true writes the row first (a lost reply).
        public readonly Queue<(string Kind, bool Committed, string Error)> PutFails = [];
        public Task<RecordResult> GetAsync(string kind, string id) => Task.FromResult(Intercept?.Invoke(kind, id)
            ?? (Rows.TryGetValue($"{kind}/{id}", out var r) ? new RecordResult(null, r.Version, [.. r.Body]) : new("not-found", 0, null)));
        public Task<RecordResult> PutAsync(string kind, string id, long expected, byte[] body)
        {
            var version = Rows.TryGetValue($"{kind}/{id}", out var r) ? r.Version : 0;
            if (PutFails.TryPeek(out var f) && f.Kind == kind)
            {
                PutFails.Dequeue();
                if (f.Committed && version == expected) { Rows[$"{kind}/{id}"] = (version + 1, [.. body]); }
                return Task.FromResult(new RecordResult(f.Error, 0, null));
            }
            if (version != expected) return Task.FromResult(new RecordResult("conflict", version, null));
            Rows[$"{kind}/{id}"] = (version + 1, [.. body]);
            return Task.FromResult(new RecordResult(null, version + 1, null));
        }
    }

    sealed class Store : IKeyValueStore
    {
        public readonly Dictionary<string, byte[]> Values = [];
        public Task<byte[]?> GetAsync(string key) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task PutAsync(string key, byte[] value) { Values[key] = value; return Task.CompletedTask; }
        public Task DeleteAsync(string key) { Values.Remove(key); return Task.CompletedTask; }
    }

    sealed record Device(string Id, Store Store, AccountKeyring Ring, ECDiffieHellman Key);

    static Device Make(Records records, ECDiffieHellman? key = null)
    {
        key ??= ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var p = key.ExportParameters(false);
        var id = Codec.Hex(SHA256.HashData([4, .. p.Q.X!, .. p.Q.Y!]).AsSpan(0, 16));
        var store = new Store();
        return new(id, store, new AccountKeyring(records, new(id, key), Account, store), key);
    }

    static P1Manifest ManifestOf(Records r) => AccountKeyring.ReadManifest(r.Rows["manifest/p1"].Body, Account)!;

    [Fact]
    public async Task A_second_device_waits_a_holder_wraps_to_it_and_both_then_hold_the_same_key()
    {
        var records = new Records();
        var a = Make(records); var b = Make(records);
        var first = await a.Ring.PullAsync();
        Assert.Equal(AccountKeyringState.Ready, first.State);
        Assert.Equal([a.Id], ManifestOf(records).Holders);
        Assert.True(records.Rows.ContainsKey($"keywrap/{a.Id}"));

        Assert.Equal(AccountKeyringState.Waiting, (await b.Ring.PullAsync()).State);
        Assert.Equal([b.Id], ManifestOf(records).Pending.Select(p => p.Id));
        Assert.Equal(AccountKeyringState.Waiting, (await b.Ring.PullAsync()).State);
        Assert.Single(ManifestOf(records).Pending);

        Assert.Equal(AccountKeyringState.Ready, (await a.Ring.PullAsync()).State);
        Assert.Equal([a.Id, b.Id], ManifestOf(records).Holders);
        Assert.Empty(ManifestOf(records).Pending);

        var second = await b.Ring.PullAsync();
        Assert.Equal(AccountKeyringState.Ready, second.State);
        Assert.Equal(first.Key!.EpochKey, second.Key!.EpochKey);
        Assert.Equal(first.Key.Epoch, second.Key.Epoch);
    }

    // The holder wrapped to the pending device but its manifest update conflicted and it went away:
    // the recipient promotes itself once its key checks out, and then serves the next device.
    [Fact]
    public async Task An_interrupted_handoff_promotes_the_wrapped_device_which_then_serves_others()
    {
        var records = new Records();
        var a = Make(records); var b = Make(records); var c = Make(records);
        var first = await a.Ring.PullAsync();
        Assert.Equal(AccountKeyringState.Waiting, (await b.Ring.PullAsync()).State);
        records.PutFails.Enqueue(("manifest", false, "conflict"));
        Assert.Equal(AccountKeyringState.Ready, (await a.Ring.PullAsync()).State);
        Assert.True(records.Rows.ContainsKey($"keywrap/{b.Id}"));
        Assert.Equal([b.Id], ManifestOf(records).Pending.Select(p => p.Id));

        records.PutFails.Enqueue(("manifest", false, "conflict"));
        Assert.Equal(AccountKeyringState.Ready, (await b.Ring.PullAsync()).State);
        Assert.Equal([a.Id], ManifestOf(records).Holders);
        var second = await b.Ring.PullAsync();
        Assert.Equal(first.Key!.EpochKey, second.Key!.EpochKey);
        Assert.Equal([a.Id, b.Id], ManifestOf(records).Holders);
        Assert.Empty(ManifestOf(records).Pending);

        Assert.Equal(AccountKeyringState.Waiting, (await c.Ring.PullAsync()).State);
        Assert.Equal(AccountKeyringState.Ready, (await b.Ring.PullAsync()).State);
        Assert.Equal(first.Key.EpochKey, (await c.Ring.PullAsync()).Key!.EpochKey);
    }

    [Fact]
    public async Task A_device_whose_storage_was_cleared_recovers_the_key_from_its_own_wrap()
    {
        var records = new Records();
        var a = Make(records);
        var key = (await a.Ring.PullAsync()).Key!;
        a.Store.Values.Clear();
        var again = await a.Ring.PullAsync();
        Assert.Equal(AccountKeyringState.Ready, again.State);
        Assert.Equal(key.EpochKey, again.Key!.EpochKey);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static async Task<WeakReference> PulledAndDropped(Records records)
    {
        var a = Make(records);
        Assert.Equal(AccountKeyringState.Ready, (await a.Ring.PullAsync()).State);
        Assert.Equal(0, AccountKeyring.GatesHeld(a.Store));
        return new WeakReference(a.Store);
    }

    // The pass gate outlives neither the pass nor its store: a dropped adapter's store can be collected.
    [Fact]
    public async Task A_finished_pass_keeps_no_gate_and_a_dropped_store_can_be_collected()
    {
        var gone = await PulledAndDropped(new Records());
        for (var i = 0; i < 5 && gone.IsAlive; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Assert.False(gone.IsAlive);
    }

    // A manifest the relay committed but whose reply never came (or a crash before the key was kept) still has its key here.
    [Fact]
    public async Task A_created_manifest_whose_reply_was_lost_keeps_its_key_and_its_own_wrap()
    {
        var records = new Records();
        var a = Make(records);
        records.PutFails.Enqueue(("manifest", true, "transport"));
        Assert.Equal(AccountKeyringState.Unavailable, (await a.Ring.PullAsync()).State);
        var restarted = new AccountKeyring(records, new(a.Id, a.Key), Account, a.Store);
        var got = await restarted.PullAsync();
        Assert.Equal((AccountKeyringState.Ready, ManifestOf(records).Epoch), (got.State, got.Key!.Epoch));
        a.Store.Values.Clear();
        Assert.Equal(got.Key.EpochKey, (await restarted.PullAsync()).Key!.EpochKey);
    }

    // A create whose write may still land is retried with the same candidate, and dropped once another device's wins.
    [Fact]
    public async Task A_create_that_did_not_land_retries_its_own_candidate_and_yields_to_another_device()
    {
        var records = new Records();
        var a = Make(records);
        records.PutFails.Enqueue(("manifest", false, "transport"));
        await a.Ring.PullAsync();
        var staged = a.Store.Values.Single().Value;
        var got = await a.Ring.PullAsync();
        Assert.Equal((AccountKeyringState.Ready, Codec.Hex(staged.AsSpan(0, 16))), (got.State, got.Key!.Epoch));

        var other = new Records();
        var b = Make(other); var c = Make(other);
        other.PutFails.Enqueue(("manifest", false, "transport"));
        await b.Ring.PullAsync();
        Assert.Equal(AccountKeyringState.Ready, (await c.Ring.PullAsync()).State);
        Assert.Equal(AccountKeyringState.Waiting, (await b.Ring.PullAsync()).State);
        Assert.Empty(b.Store.Values);
    }

    // The only holder's own wrap failed when it created the key: a later pull puts it back, so clearing storage still recovers.
    [Fact]
    public async Task A_failed_first_wrap_is_repaired_on_a_later_pull()
    {
        var records = new Records();
        var a = Make(records);
        records.PutFails.Enqueue(("keywrap", false, "transport"));
        var key = (await a.Ring.PullAsync()).Key!;
        Assert.False(records.Rows.ContainsKey($"keywrap/{a.Id}"));
        Assert.Equal(AccountKeyringState.Ready, (await a.Ring.PullAsync()).State);
        a.Store.Values.Clear();
        Assert.Equal(key.EpochKey, (await a.Ring.PullAsync()).Key!.EpochKey);
    }

    [Fact]
    public async Task A_pending_entry_whose_point_is_not_its_id_is_dropped_and_never_wrapped_to()
    {
        var records = new Records();
        var a = Make(records); var b = Make(records);
        await a.Ring.PullAsync();
        await b.Ring.PullAsync();
        var m = ManifestOf(records);
        var forged = new P1Pending(new string('f', 32), m.Pending[0].Dh);
        records.Rows["manifest/p1"] = (records.Rows["manifest/p1"].Version, AccountKeyring.EncodeManifest(m with { Pending = [.. m.Pending, forged] }));
        Assert.Equal(1, ManifestOf(records).Dropped);

        await a.Ring.PullAsync();
        Assert.Equal([a.Id, b.Id], ManifestOf(records).Holders);
        Assert.Equal(0, ManifestOf(records).Dropped);
        Assert.False(records.Rows.ContainsKey($"keywrap/{forged.Id}"));
    }

    [Fact]
    public async Task A_kept_key_that_does_not_match_the_manifest_commitment_is_discarded()
    {
        var records = new Records();
        var a = Make(records); var b = Make(records);
        await a.Ring.PullAsync();
        await b.Store.PutAsync(AccountKeyring.StoreKey(Account), [.. Convert.FromHexString(ManifestOf(records).Epoch), .. Enumerable.Repeat((byte)7, 32)]);
        Assert.Equal(AccountKeyringState.Waiting, (await b.Ring.PullAsync()).State);
        Assert.Empty(b.Store.Values);
    }

    [Fact]
    public async Task Of_two_devices_creating_at_once_one_key_wins_and_the_other_device_waits_for_it()
    {
        var records = new Records();
        var a = Make(records); var b = Make(records);
        var misses = 2;
        records.Intercept = (kind, _) => kind == "manifest" && misses-- > 0 ? new("not-found", 0, null) : null;
        var ra = await a.Ring.PullAsync();
        var rb = await b.Ring.PullAsync();
        Assert.Equal([AccountKeyringState.Ready, AccountKeyringState.Waiting], new[] { ra.State, rb.State });
        Assert.Single(ManifestOf(records).Holders);
        Assert.Empty(b.Store.Values);
    }

    [Fact]
    public async Task A_manifest_that_is_not_canonical_or_names_another_account_is_refused()
    {
        var records = new Records();
        await Make(records).Ring.PullAsync();
        var body = records.Rows["manifest/p1"].Body;
        Assert.NotNull(AccountKeyring.ReadManifest(body, Account));
        Assert.Null(AccountKeyring.ReadManifest(body, "999"));
        var loose = JsonNode.Parse(body)!.ToJsonString(new() { WriteIndented = true });
        Assert.Null(AccountKeyring.ReadManifest(Encoding.UTF8.GetBytes(loose), Account));
        Assert.Null(AccountKeyring.ReadManifest("{\"v\":\"p1\"}"u8.ToArray(), Account));
        Assert.Null(AccountKeyring.ReadManifest([0xff, 0xfe], Account));
    }

    [Fact]
    public async Task A_refused_relay_read_leaves_the_keyring_unavailable_without_drawing_a_key()
    {
        var records = new Records { Intercept = (_, _) => new("needs-device-approval", 0, null) };
        var a = Make(records);
        Assert.Equal(new AccountKeyringPull(AccountKeyringState.Unavailable, Reason: "needs-device-approval"), await a.Ring.PullAsync());
        Assert.Empty(a.Store.Values);
    }

    // tests/fixtures/account-keyring-p1.json: rows written by pwa/js/account-keyring.js.
    static readonly JsonNode V = JsonNode.Parse(File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "fixtures", "account-keyring-p1.json")))!;
    static string T(JsonNode? n) => n!.GetValue<string>();

    static (Records, Device) FromPwa(string rows, int scalar, Records? shared = null)
    {
        var records = shared ?? new Records();
        foreach (var r in V[rows]!.AsArray().Where(_ => shared is null))
            records.Rows[$"{T(r!["kind"])}/{T(r["id"])}"] = (r["version"]!.GetValue<long>(), Convert.FromHexString(T(r["body"])));
        var device = V["devices"]!.AsArray().Single(d => d!["scalar"]!.GetValue<int>() == scalar)!;
        var point = Convert.FromHexString(T(device["point"]));
        var scalarBytes = new byte[32]; scalarBytes[^1] = (byte)scalar;
        var key = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256, D = scalarBytes, Q = new ECPoint { X = point[1..33], Y = point[33..65] },
        });
        var made = Make(records, key);
        Assert.Equal(T(device["id"]), made.Id);
        return (records, made);
    }

    [Fact]
    public async Task Pwa_written_manifest_and_wraps_open_here_byte_for_byte()
    {
        var (records, b) = FromPwa("served", 2);
        var body = records.Rows["manifest/p1"].Body;
        var m = AccountKeyring.ReadManifest(body, Account)!;
        Assert.Equal(body, AccountKeyring.EncodeManifest(m));
        Assert.Equal(T(V["manifestHash"]), AccountKeyring.ManifestHash(m));
        Assert.Equal(T(V["addHash"]), AccountKeyring.AddHash(Convert.FromHexString(T(V["devices"]![1]!["point"]))));
        Assert.Equal(m.Commitment, Codec.Base64Url(AccountKey.KeyCommitment(Convert.FromHexString(T(V["epochKey"])),
            new(Account, AccountKeyring.Generation, T(V["epoch"])))));

        var got = await b.Ring.PullAsync();
        Assert.Equal(AccountKeyringState.Ready, got.State);
        Assert.Equal(T(V["epochKey"]), Codec.Hex(got.Key!.EpochKey));
        Assert.Equal(T(V["epoch"]), got.Key.Epoch);
    }

    [Fact]
    public async Task A_pwa_created_keyring_is_served_by_this_port_to_the_pwa_asked_device()
    {
        var (records, a) = FromPwa("pending", 3);
        Assert.Equal(T(V["epochKey"]), Codec.Hex((await a.Ring.PullAsync()).Key!.EpochKey));
        var (_, b) = FromPwa("pending", 2, records);
        Assert.Equal(b.Id, ManifestOf(records).Holders[^1]);
        Assert.Equal(T(V["epochKey"]), Codec.Hex((await b.Ring.PullAsync()).Key!.EpochKey));
    }

    [Fact]
    public async Task An_identity_whose_device_id_is_not_its_keys_publishes_nothing()
    {
        var records = new Records();
        var a = Make(records);
        var ring = new AccountKeyring(records, new(new string('0', 32), a.Key), Account, a.Store);
        var pull = await ring.PullAsync();
        Assert.Equal(AccountKeyringState.Unavailable, pull.State);
        Assert.Equal("identity", pull.Reason);
        Assert.Empty(records.Rows);
        Assert.Empty(a.Store.Values);
    }

    // #8196 review: an identity key it cannot read is the same unusable identity, not an exception.
    [Fact]
    public async Task An_identity_on_another_curve_or_disposed_is_unavailable_not_thrown()
    {
        var records = new Records();
        using var p384 = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP384);
        var pull = await new AccountKeyring(records, new(new string('0', 32), p384), Account, new Store()).PullAsync();
        Assert.Equal(("identity", AccountKeyringState.Unavailable), (pull.Reason, pull.State));
        var a = Make(records);
        a.Key.Dispose();
        pull = await new AccountKeyring(records, new(a.Id, a.Key), Account, a.Store).PullAsync();
        Assert.Equal(("identity", AccountKeyringState.Unavailable), (pull.Reason, pull.State));
        Assert.Empty(records.Rows);
    }

    // CCR on #9539: a public-only key could self-wrap but never unwrap, so it publishes nothing.
    [Fact]
    public async Task A_public_only_identity_is_unavailable_and_publishes_nothing()
    {
        var records = new Records();
        using var full = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var publicOnly = ECDiffieHellman.Create(full.ExportParameters(false));
        var a = Make(records, publicOnly);
        var pull = await a.Ring.PullAsync();
        Assert.Equal(("identity", AccountKeyringState.Unavailable), (pull.Reason, pull.State));
        Assert.Empty(records.Rows);
        Assert.Empty(a.Store.Values);
    }

    // #8196 review: a device whose ask the relay refused is not waiting to be wrapped.
    [Fact]
    public async Task A_refused_ask_is_unavailable_with_its_reason_and_the_next_pass_asks_again()
    {
        var records = new Records();
        var a = Make(records); var b = Make(records);
        await a.Ring.PullAsync();
        records.PutFails.Enqueue(("manifest", false, "unauthorized"));
        var pull = await b.Ring.PullAsync();
        Assert.Equal(("unauthorized", AccountKeyringState.Unavailable), (pull.Reason, pull.State));
        Assert.Empty(ManifestOf(records).Pending);
        Assert.Equal(AccountKeyringState.Waiting, (await b.Ring.PullAsync()).State);
        Assert.Equal([b.Id], ManifestOf(records).Pending.Select(p => p.Id));
    }

    // Each get waits for the other caller's, so two unserialized pulls both read an empty store,
    // and the second put lags, so one pull's candidate is overwritten after its manifest committed.
    sealed class Meeting(IKeyValueStore inner) : IKeyValueStore
    {
        int arrived, puts;
        readonly TaskCompletionSource both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<byte[]?> GetAsync(string key)
        {
            var value = await inner.GetAsync(key);
            if (Interlocked.Increment(ref arrived) >= 2) { both.TrySetResult(); }
            await Task.WhenAny(both.Task, Task.Delay(300));
            return value;
        }
        public async Task PutAsync(string key, byte[] value)
        {
            if (Interlocked.Increment(ref puts) == 2) await Task.Delay(300);
            await inner.PutAsync(key, value);
        }
        public Task DeleteAsync(string key) => inner.DeleteAsync(key);
    }

    [Fact]
    public async Task Overlapping_creates_on_one_device_stage_one_key_so_a_lost_reply_never_loses_it()
    {
        var records = new Records();
        var a = Make(records);
        var store = new Meeting(a.Store);
        var one = new AccountKeyring(records, new(a.Id, a.Key), Account, store);
        var two = new AccountKeyring(records, new(a.Id, a.Key), Account, store);
        // The first manifest put commits, but its reply is lost.
        records.PutFails.Enqueue(("manifest", true, "network"));
        await Task.WhenAll(one.PullAsync(), two.PullAsync());
        var after = await one.PullAsync();
        Assert.Equal(AccountKeyringState.Ready, after.State);
        Assert.Equal(ManifestOf(records).Commitment, Codec.Base64Url(AccountKey.KeyCommitment(after.Key!.EpochKey,
            new(Account, AccountKeyring.Generation, after.Key.Epoch))));
    }

    // A second adapter object over the same persisted store, as a separate service instance would be.
    sealed class Adapter(IKeyValueStore inner) : IKeyValueStore
    {
        public object Scope => inner;
        public Task<byte[]?> GetAsync(string key) => inner.GetAsync(key);
        public Task PutAsync(string key, byte[] value) => inner.PutAsync(key, value);
        public Task DeleteAsync(string key) => inner.DeleteAsync(key);
    }

    [Fact]
    public async Task Overlapping_creates_through_separate_adapters_of_one_store_stage_one_key()
    {
        var records = new Records();
        var a = Make(records);
        var store = new Meeting(a.Store);
        var one = new AccountKeyring(records, new(a.Id, a.Key), Account, new Adapter(store));
        var two = new AccountKeyring(records, new(a.Id, a.Key), Account, new Adapter(store));
        records.PutFails.Enqueue(("manifest", true, "network"));
        await Task.WhenAll(one.PullAsync(), two.PullAsync());
        var after = await one.PullAsync();
        Assert.Equal(AccountKeyringState.Ready, after.State);
        Assert.Equal(ManifestOf(records).Commitment, Codec.Base64Url(AccountKey.KeyCommitment(after.Key!.EpochKey,
            new(Account, AccountKeyring.Generation, after.Key.Epoch))));
    }

    // Adapters that name their persisted storage by path, each with its own string object.
    sealed class PathAdapter(IKeyValueStore inner, string path) : IKeyValueStore
    {
        public object Scope { get; } = new string(path.ToCharArray());
        public Task<byte[]?> GetAsync(string key) => inner.GetAsync(key);
        public Task PutAsync(string key, byte[] value) => inner.PutAsync(key, value);
        public Task DeleteAsync(string key) => inner.DeleteAsync(key);
    }

    [Fact]
    public async Task Overlapping_creates_through_adapters_with_equal_but_distinct_scope_strings_stage_one_key()
    {
        var records = new Records();
        var a = Make(records);
        var store = new Meeting(a.Store);
        var path = @"C:\keys\" + Guid.NewGuid().ToString("N");
        PathAdapter first = new(store, path), second = new(store, path);
        Assert.NotSame(first.Scope, second.Scope);
        var one = new AccountKeyring(records, new(a.Id, a.Key), Account, first);
        var two = new AccountKeyring(records, new(a.Id, a.Key), Account, second);
        records.PutFails.Enqueue(("manifest", true, "network"));
        await Task.WhenAll(one.PullAsync(), two.PullAsync());
        Assert.Equal(0, AccountKeyring.GatesHeld(path));
        var after = await one.PullAsync();
        Assert.Equal(AccountKeyringState.Ready, after.State);
        Assert.Equal(ManifestOf(records).Commitment, Codec.Base64Url(AccountKey.KeyCommitment(after.Key!.EpochKey,
            new(Account, AccountKeyring.Generation, after.Key.Epoch))));
    }

    // A listed device whose wrap the relay refused to read reports why, not that it is waiting.
    [Fact]
    public async Task A_refused_keywrap_read_is_unavailable_with_its_reason()
    {
        var records = new Records();
        var a = Make(records); var b = Make(records);
        await a.Ring.PullAsync();
        await b.Ring.PullAsync();
        await a.Ring.PullAsync();
        Assert.Contains(b.Id, ManifestOf(records).Holders);
        records.Intercept = (kind, id) => kind == AccountKeyring.KeywrapKind && id == b.Id ? new("transport", 0, null) : null;

        var pull = await b.Ring.PullAsync();
        Assert.Equal((AccountKeyringState.Unavailable, "transport"), (pull.State, pull.Reason));
        records.Intercept = null;
        Assert.Equal(AccountKeyringState.Ready, (await b.Ring.PullAsync()).State);
    }

    // §6 Flow 3: a refused entry is dropped from pending; one that only failed for now stays to retry.
    [Fact]
    public async Task A_pending_device_whose_wrap_the_relay_refuses_is_dropped_not_retried()
    {
        var records = new Records();
        var a = Make(records); var b = Make(records);
        await a.Ring.PullAsync();
        await b.Ring.PullAsync();
        records.PutFails.Enqueue(("keywrap", false, "conflict"));
        await a.Ring.PullAsync();
        Assert.Equal([b.Id], ManifestOf(records).Pending.Select(p => p.Id));

        records.PutFails.Enqueue(("keywrap", false, "bad-request"));
        await a.Ring.PullAsync();
        Assert.Empty(ManifestOf(records).Pending);
        Assert.Equal([a.Id], ManifestOf(records).Holders);
        Assert.False(records.Rows.ContainsKey($"keywrap/{b.Id}"));
    }

    // A pending entry with an escaped lone surrogate is dropped, as the web app drops it, rather than
    // making the whole manifest unreadable.
    [Fact]
    public void A_pending_entry_with_a_lone_surrogate_is_dropped_not_the_manifest()
    {
        var m = AccountKeyring.ReadManifest(FromPwa("served", 2).Item1.Rows["manifest/p1"].Body, Account)!;
        var bad = AccountKeyring.EncodeManifest(m with { Pending = [new(new string('a', 32), "\ud800")] });
        Assert.Contains("\\ud800", Encoding.UTF8.GetString(bad));

        var read = AccountKeyring.ReadManifest(bad, Account);
        Assert.NotNull(read);
        Assert.Empty(read!.Pending);
        Assert.Equal(1, read.Dropped);
    }
}
