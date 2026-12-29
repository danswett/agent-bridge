using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using AgentBridge.App.Core;
using AgentBridge.Roster;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Your order roams on Windows (#759 W4; pwa/js/order-roam-wire.js): the switch, the keyring wait, the
// debounced push, and what arrives drawn only once the list is quiet.
public sealed class OrderRoamingTests
{
    const string Account = "12345";
    static readonly OrderEntry[] List = [E("a", 3), E("b", 2), E("c", 1)];
    static OrderEntry E(string id, int minute) => new("h1", Make.Session(id, updated: Make.T0.AddMinutes(minute)));
    static string K(string id) => SessionOrder.KeyOf("h1", id);

    // Fired whenever a record call finishes or the roaming reports, so tests await a signal rather than a clock.
    sealed class Pulse
    {
        TaskCompletionSource t = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Current => Volatile.Read(ref t).Task;
        public void Fire() => Interlocked.Exchange(ref t, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    sealed class Records(Pulse pulse) : IAccountRecords
    {
        public readonly Dictionary<string, (long Version, byte[] Body)> Rows = [];
        public int Calls, OrderPuts, FailOrderPuts, GetsStarted, GetsDone, OrderGets;
        public Func<RecordResult>? Answer;
        public TaskCompletionSource? Hold, PutHold, WrapGetHold;
        public int ManifestPutsStarted, WrapGetsStarted, FailWrapPuts;
        public async Task<RecordResult> GetAsync(string kind, string id)
        {
            Interlocked.Increment(ref GetsStarted);
            if (kind == "order") { Interlocked.Increment(ref OrderGets); }
            try
            {
                Calls++;
                if (Hold is { } hold) { pulse.Fire(); await hold.Task; }
                if (kind == AccountKeyring.KeywrapKind)
                {
                    Interlocked.Increment(ref WrapGetsStarted);
                    if (WrapGetHold is { } wrapHold) { pulse.Fire(); await wrapHold.Task; }
                }
                return Answer?.Invoke() ?? (Rows.TryGetValue($"{kind}/{id}", out var r) ? new RecordResult(null, r.Version, r.Body) : new("not-found", 0, null));
            }
            finally { Interlocked.Increment(ref GetsDone); pulse.Fire(); }
        }
        public async Task<RecordResult> PutAsync(string kind, string id, long expected, byte[] body)
        {
            if (kind == AccountKeyring.ManifestKind)
            {
                Interlocked.Increment(ref ManifestPutsStarted);
                if (PutHold is { } hold) { pulse.Fire(); await hold.Task; }
            }
            var r = await Put(kind, id, expected, body);
            pulse.Fire();
            return r;
        }
        Task<RecordResult> Put(string kind, string id, long expected, byte[] body)
        {
            Calls++;
            if (Answer is not null) { return Task.FromResult(Answer()); }
            if (kind == "order" && FailOrderPuts > 0) { FailOrderPuts--; return Task.FromResult(new RecordResult("transport", 0, null)); }
            if (kind == AccountKeyring.KeywrapKind && FailWrapPuts > 0) { FailWrapPuts--; return Task.FromResult(new RecordResult("transport", 0, null)); }
            if (kind == "order") { OrderPuts++; }
            var version = Rows.TryGetValue($"{kind}/{id}", out var r) ? r.Version : 0;
            if (version != expected) { return Task.FromResult(new RecordResult("conflict", version, null)); }
            Rows[$"{kind}/{id}"] = (version + 1, body);
            return Task.FromResult(new RecordResult(null, version + 1, null));
        }
    }

    sealed class Device
    {
        public readonly SessionOrder Order = new(null);
        public readonly MemoryKeyValueStore Kept = new();
        public readonly AccountKeyringIdentity Identity;
        public readonly OrderRoaming Roaming;
        public bool Quiet = true;
        public int Redraws, Asked;

        public Device(TimeProvider time, Pulse pulse)
        {
            var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var p = key.ExportParameters(false);
            Identity = new(Codec.Hex(SHA256.HashData([4, .. p.Q.X!, .. p.Q.Y!]).AsSpan(0, 16)), key);
            Order.Arrange(List);
            Roaming = new(Order, time, () => { Asked++; return Quiet; }, () => { Redraws++; pulse.Fire(); }, kept: Kept);
            Roaming.Changed += pulse.Fire;
        }

        public Task<AccountKeyringPull> Keyring(Records records) => new AccountKeyring(records, Identity, Account, Kept).PullAsync();
        public void Connect(Records records) => Roaming.Connected(records, Identity, Account);
        public bool HoldsKey => Kept.GetAsync(AccountKeyring.StoreKey(Account)).Result is not null;
        public string View()
        {
            var r = Order.Arrange(List);
            return string.Join(",", r.Pinned.Select(e => e.Session.Id)) + "|" + string.Join(",", r.Sessions.Select(e => e.Session.Id));
        }
    }

    // OrderSync yields once per cycle, so what it settles lands a moment later: wait for the next pulse.
    async Task Until(Func<bool> done, [CallerArgumentExpression(nameof(done))] string what = "")
    {
        while (true)
        {
            var next = pulse.Current;
            if (done()) { return; }
            try { await next.WaitAsync(TimeSpan.FromSeconds(60)); }
            catch (TimeoutException) { Assert.Fail($"timed out waiting for {what}"); }
        }
    }

    readonly FakeTimeProvider time = new();
    readonly Pulse pulse = new();
    readonly Records records;

    public OrderRoamingTests() => records = new(pulse);

    [Fact]
    public void Off_does_nothing()
    {
        var a = new Device(time, pulse);
        a.Connect(records);
        a.Order.SetPinned(K("b"), true);
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal((0, OrderRoamState.Off, false), (records.Calls, a.Roaming.State, a.Roaming.Running));
    }

    [Fact]
    public async Task A_device_no_holder_has_wrapped_to_waits_and_pushes_nothing()
    {
        var a = new Device(time, pulse);
        Assert.Equal(AccountKeyringState.Ready, (await a.Keyring(records)).State);
        var b = new Device(time, pulse);
        b.Roaming.SetEnabled(true);
        b.Connect(records);
        Assert.Equal(OrderRoamState.Waiting, b.Roaming.State);
        Assert.Equal("Waiting for another of your devices", b.Roaming.Line);
        b.Order.SetPinned(K("b"), true);
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, records.OrderPuts);
    }

    [Fact]
    public async Task Own_edits_are_pushed_once_a_second_after_the_last()
    {
        var a = new Device(time, pulse);
        a.Roaming.SetEnabled(true);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        var puts = records.OrderPuts;
        a.Order.SetPinned(K("b"), true);
        time.Advance(TimeSpan.FromMilliseconds(600));
        Assert.True(a.Order.Place(K("c"), K("a"), false));
        time.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Equal(puts, records.OrderPuts);
        time.Advance(TimeSpan.FromMilliseconds(1));
        await Until(() => records.OrderPuts == puts + 1);
        Assert.Equal(puts + 1, records.OrderPuts);
    }

    [Fact]
    public async Task The_periodic_pull_does_not_publish_an_edit_before_the_debounce()
    {
        var a = new Device(time, pulse);
        a.Roaming.SetEnabled(true);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        time.Advance(OrderRoaming.PullEvery - TimeSpan.FromMilliseconds(500));
        a.Order.SetPinned(K("b"), true);
        var (gets, puts) = (records.OrderGets, records.OrderPuts);
        time.Advance(TimeSpan.FromMilliseconds(600)); // the 30s pull falls inside the edit's debounce
        await a.Roaming.Ticked.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(puts, records.OrderPuts);
        time.Advance(TimeSpan.FromMilliseconds(400)); // the debounce ends: the push runs
        await Until(() => records.OrderPuts > puts && records.GetsStarted == records.GetsDone);
        // Only the push read and wrote: a pull inside the debounce would have published the edit early.
        Assert.Equal((1, puts + 1), (records.OrderGets - gets, records.OrderPuts));
    }

    [Fact]
    public async Task What_arrives_waits_while_the_list_is_held_and_is_drawn_at_release()
    {
        Device a = new(time, pulse), b = new(time, pulse);
        await a.Keyring(records); await b.Keyring(records); await a.Keyring(records);
        a.Roaming.SetEnabled(true); b.Roaming.SetEnabled(true);
        a.Connect(records); b.Connect(records);
        await Until(() => (a.Roaming.State, b.Roaming.State) == (OrderRoamState.Synced, OrderRoamState.Synced));
        var puts = records.OrderPuts;
        a.Order.SetPinned(K("b"), true);
        time.Advance(OrderRoaming.PushDelay);
        await Until(() => records.OrderPuts == puts + 1);
        b.Quiet = false;
        var asked = b.Asked;
        time.Advance(OrderRoaming.PullEvery);
        await Until(() => b.Asked > asked);
        Assert.Equal(("|a,b,c", 0), (b.View(), b.Redraws));
        b.Quiet = true;
        b.Roaming.Release();
        Assert.Equal(("b|a,c", 1), (b.View(), b.Redraws));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Turning_off_or_signing_out_forgets_the_key_and_stops_the_timers(bool signOut)
    {
        var a = new Device(time, pulse);
        a.Roaming.SetEnabled(true);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        a.Order.SetPinned(K("b"), true);
        Assert.True(a.HoldsKey && a.Roaming.Running);
        if (signOut) { a.Roaming.SignedOut(); } else { a.Roaming.SetEnabled(false); }
        var (calls, puts) = (records.Calls, records.OrderPuts);
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal((false, false, calls, puts), (a.HoldsKey, a.Roaming.Running, records.Calls, records.OrderPuts));
    }

    // The creator is the only holder until its own wrap is in place; forgetting the key before then would leave
    // the account with a manifest no device can ever open.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Off_or_sign_out_while_the_creators_own_wrap_is_pending_keeps_the_key(bool signOut)
    {
        var a = new Device(time, pulse);
        var h = records.WrapGetHold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        a.Roaming.SetEnabled(true);
        a.Connect(records);
        await Until(() => records.WrapGetsStarted > 0);
        if (signOut) { a.Roaming.SignedOut(); } else { a.Roaming.SetEnabled(false); }
        records.WrapGetHold = null;
        h.SetResult();
        await Until(() => records.GetsStarted == records.GetsDone);
        Assert.True(a.HoldsKey);
        Assert.False(records.Rows.ContainsKey($"{AccountKeyring.KeywrapKind}/{a.Identity.DeviceId}"));
        a.Roaming.SetEnabled(true);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        Assert.True(records.Rows.ContainsKey($"{AccountKeyring.KeywrapKind}/{a.Identity.DeviceId}"));
        if (signOut) { a.Roaming.SignedOut(); } else { a.Roaming.SetEnabled(false); }
        Assert.False(a.HoldsKey);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Off_or_sign_out_after_the_creators_own_wrap_failed_keeps_the_key(bool signOut)
    {
        var a = new Device(time, pulse);
        records.FailWrapPuts = 1;
        a.Roaming.SetEnabled(true);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        Assert.False(records.Rows.ContainsKey($"{AccountKeyring.KeywrapKind}/{a.Identity.DeviceId}"));
        if (signOut) { a.Roaming.SignedOut(); } else { a.Roaming.SetEnabled(false); }
        Assert.True(a.HoldsKey);
        var b = new Device(time, pulse);
        Assert.Equal(AccountKeyringState.Waiting, (await b.Keyring(records)).State);
        a.Roaming.SetEnabled(true);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        Assert.True(records.Rows.ContainsKey($"{AccountKeyring.KeywrapKind}/{a.Identity.DeviceId}"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_first_create_whose_put_lands_after_off_or_sign_out_is_kept(bool signOut)
    {
        var a = new Device(time, pulse);
        var h = records.PutHold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        a.Roaming.SetEnabled(true);
        a.Connect(records);
        await Until(() => records.ManifestPutsStarted > 0);
        if (signOut) { a.Roaming.SignedOut(); } else { a.Roaming.SetEnabled(false); }
        records.PutHold = null;
        h.SetResult();
        await Until(() => records.Rows.ContainsKey($"{AccountKeyring.ManifestKind}/{AccountKeyring.ManifestId}"));
        a.Roaming.SetEnabled(true);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
    }

    [Fact]
    public async Task A_push_whose_put_failed_is_retried_on_the_next_pull()
    {
        var a = new Device(time, pulse);
        a.Roaming.SetEnabled(true);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        records.FailOrderPuts = 1;
        a.Order.SetPinned(K("b"), true);
        time.Advance(OrderRoaming.PushDelay);
        await Until(() => a.Roaming.State == OrderRoamState.NotFullySynced);
        var puts = records.OrderPuts;
        time.Advance(OrderRoaming.PullEvery);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        Assert.Equal(puts + 1, records.OrderPuts);
    }

    [Fact]
    public async Task A_running_holder_serves_a_device_that_joins_later()
    {
        Device a = new(time, pulse), b = new(time, pulse);
        a.Roaming.SetEnabled(true);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        b.Roaming.SetEnabled(true);
        b.Connect(records);
        Assert.Equal(OrderRoamState.Waiting, b.Roaming.State);
        // The first tick's Serve wraps the key to b (b's own pass that tick may run first and still wait);
        // the next tick's pass finds the wrap and syncs.
        time.Advance(OrderRoaming.PullEvery);
        await Until(() => records.Rows.ContainsKey($"{AccountKeyring.KeywrapKind}/{b.Identity.DeviceId}"));
        time.Advance(OrderRoaming.PullEvery);
        await Until(() => b.Roaming.State == OrderRoamState.Synced);
        Assert.Equal((OrderRoamState.Synced, OrderRoamState.Synced), (a.Roaming.State, b.Roaming.State));
    }

    [Fact]
    public async Task Signing_out_after_the_link_dropped_still_forgets_the_key()
    {
        var a = new Device(time, pulse);
        a.Roaming.SetEnabled(true);
        var relay = new object();
        void Saw(FleetState s) => a.Roaming.Saw(s, s == FleetState.Connected ? relay : null, s == FleetState.Connected ? Account : null, () => (records, a.Identity));
        Saw(FleetState.Connected);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        Saw(FleetState.Connecting);
        Assert.True(a.HoldsKey);
        Saw(FleetState.SignedOut);
        await Until(() => !a.HoldsKey);
    }

    [Fact]
    public async Task What_arrived_before_a_reconnect_is_still_drawn_at_release()
    {
        Device a = new(time, pulse), b = new(time, pulse);
        await a.Keyring(records); await b.Keyring(records); await a.Keyring(records);
        a.Roaming.SetEnabled(true); b.Roaming.SetEnabled(true);
        a.Connect(records); b.Connect(records);
        await Until(() => (a.Roaming.State, b.Roaming.State) == (OrderRoamState.Synced, OrderRoamState.Synced));
        var puts = records.OrderPuts;
        a.Order.SetPinned(K("b"), true);
        time.Advance(OrderRoaming.PushDelay);
        await Until(() => records.OrderPuts == puts + 1);
        b.Quiet = false;
        var asked = b.Asked;
        time.Advance(OrderRoaming.PullEvery);
        await Until(() => b.Asked > asked);
        b.Roaming.Disconnected();
        asked = b.Asked;
        b.Connect(records);
        await Until(() => b.Asked > asked);
        Assert.Equal("|a,b,c", b.View());
        b.Quiet = true;
        b.Roaming.Release();
        Assert.Equal("b|a,c", b.View());
    }

    [Fact]
    public async Task What_was_staged_before_a_restart_is_drawn_at_the_first_release()
    {
        Device a = new(time, pulse), b = new(time, pulse);
        await a.Keyring(records); await b.Keyring(records); await a.Keyring(records);
        a.Roaming.SetEnabled(true); b.Roaming.SetEnabled(true);
        a.Connect(records); b.Connect(records);
        await Until(() => (a.Roaming.State, b.Roaming.State) == (OrderRoamState.Synced, OrderRoamState.Synced));
        var puts = records.OrderPuts;
        a.Order.SetPinned(K("b"), true);
        time.Advance(OrderRoaming.PushDelay);
        await Until(() => records.OrderPuts == puts + 1);
        b.Quiet = false;
        time.Advance(OrderRoaming.PullEvery);
        await Until(() => b.Order.SyncStore().Staged);
        var redraws = 0;
        var again = new OrderRoaming(b.Order, time, () => true, () => redraws++, kept: b.Kept);
        Assert.Equal("|a,b,c", b.View());
        again.Release();
        Assert.Equal(("b|a,c", 1), (b.View(), redraws));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_keyring_reply_that_lands_after_turning_off_keeps_no_key(bool signOut)
    {
        var a = new Device(time, pulse);
        a.Roaming.SetEnabled(true);
        var hold = records.Hold = new();
        a.Connect(records);
        if (signOut) { a.Roaming.SignedOut(); } else { a.Roaming.SetEnabled(false); }
        records.Hold = null;
        var g = records.GetsDone;
        hold.SetResult();
        // The late reply is dropped by Guarded, so its finishing is the only event to await.
        await Until(() => records.GetsDone > g && records.GetsStarted == records.GetsDone);
        Assert.Equal((false, 0), (a.HoldsKey, records.Rows.Count));
    }

    [Fact]
    public async Task An_order_reply_that_lands_after_signing_out_pushes_nothing()
    {
        var a = new Device(time, pulse);
        a.Roaming.SetEnabled(true);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        var (calls, puts) = (records.Calls, records.OrderPuts);
        a.Order.SetPinned(K("b"), true);
        var hold = records.Hold = new();
        time.Advance(OrderRoaming.PushDelay);
        await Until(() => records.Calls > calls);
        a.Roaming.SignedOut();
        records.Hold = null;
        var g = records.GetsDone;
        hold.SetResult();
        // The late reply is dropped by Guarded, so its finishing is the only event to await.
        await Until(() => records.GetsDone > g && records.GetsStarted == records.GetsDone);
        Assert.Equal(puts, records.OrderPuts);
    }

    [Fact]
    public async Task The_order_transport_maps_the_relays_errors_and_versions()
    {
        var t = new OrderTransport(records);
        async Task<OrderGetResult> Get(RecordResult r) { records.Answer = () => r; return await t.Get(); }
        Assert.Equal(new OrderGetResult(OrderTransportStatus.Ok), await Get(new("not-found", 3, null)));
        Assert.Equal(OrderTransportStatus.Waiting, (await Get(new("needs-device-approval", 0, null))).Status);
        Assert.Equal(OrderTransportStatus.Error, (await Get(new("rate-limited", 0, null))).Status);
        var got = await Get(new(null, 7, [1, 2]));
        Assert.Equal((OrderTransportStatus.Ok, 7L, "0102"), (got.Status, got.Version, Codec.Hex(got.Body!)));
        records.Answer = () => new("conflict", 9, null);
        Assert.Equal(new OrderPutResult(OrderTransportStatus.Conflict), await t.Put(8, [1]));
        records.Answer = () => new(null, 9, null);
        Assert.Equal(new OrderPutResult(OrderTransportStatus.Ok, 9), await t.Put(8, [1]));
        records.Answer = () => throw new IOException();
        Assert.Equal(OrderTransportStatus.Error, (await t.Put(8, [1])).Status);
        Assert.Equal(new RecordResult("transport", 0, null), await new RelayAccountRecords(() => null).GetAsync("order", "p1"));
    }

    [Fact]
    public async Task A_device_key_that_cannot_be_exported_still_opens_the_keyring()
    {
        var a = new Device(time, pulse);
        Assert.Equal(AccountKeyringState.Ready, (await a.Keyring(records)).State);
        // As DeviceKeys gives a TPM key: its public point and ECDH, never its private half.
        using var held = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var p = held.ExportParameters(false);
        byte[] point = [4, .. p.Q.X!, .. p.Q.Y!];
        using var key = AgentBridge.Transport.P256KeyPair.FromAgreement(point, peer => AccountKey.Agree(held, peer));
        Assert.False(key.IsExportable);
        var identity = OrderRoaming.IdentityOf(Codec.Hex(SHA256.HashData(point).AsSpan(0, 16)), key);
        var b = new OrderRoaming(new SessionOrder(null), time, () => true, () => { }, kept: new MemoryKeyValueStore());
        b.Changed += pulse.Fire;
        b.SetEnabled(true);
        b.Connected(records, identity, Account);
        await Until(() => b.State == OrderRoamState.Waiting);
        await a.Keyring(records);
        b.Tick();
        await Until(() => b.State == OrderRoamState.Synced);
    }

    [Fact]
    public async Task The_kept_key_survives_a_restart_encrypted_and_goes_when_deleted()
    {
        var folder = Path.Combine(Path.GetTempPath(), "ab-keyring-" + Guid.NewGuid().ToString("N"));
        try
        {
            byte[] value = [.. Enumerable.Range(0, 48).Select(i => (byte)(i + 1))];
            var first = new FileKeyValueStore(folder);
            await first.PutAsync("account-key-p1:12345", value);
            Assert.Equal(value, await first.GetAsync("account-key-p1:12345"));
            var again = new FileKeyValueStore(folder);
            // Off Windows nothing is written: values last the run, so a restart finds none (#8216 CI, ubuntu).
            if (!OperatingSystem.IsWindows())
            {
                Assert.Null(await again.GetAsync("account-key-p1:12345"));
                Assert.False(Directory.Exists(folder));
                await first.DeleteAsync("account-key-p1:12345");
                Assert.Null(await first.GetAsync("account-key-p1:12345"));
                return;
            }
            Assert.Equal(value, await again.GetAsync("account-key-p1:12345"));
            Assert.Null(await again.GetAsync("account-key-p1:other"));
            var file = Assert.Single(Directory.GetFiles(folder));
            Assert.DoesNotContain(Codec.Hex(value), Codec.Hex(File.ReadAllBytes(file)));
            File.WriteAllBytes(file, [1, 2, 3]);
            Assert.Null(await new FileKeyValueStore(folder).GetAsync("account-key-p1:12345"));
            await again.PutAsync("account-key-p1:12345", value);
            await again.DeleteAsync("account-key-p1:12345");
            Assert.Null(await new FileKeyValueStore(folder).GetAsync("account-key-p1:12345"));
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    // Settings' line under the switch (#759 W5), state by state.
    [Theory]
    [InlineData(false, true, OrderRoamState.Synced, 0, "Off")]
    [InlineData(true, false, OrderRoamState.Unavailable, -1, "Unavailable: the account keys could not be read")]
    [InlineData(true, true, OrderRoamState.Unavailable, -1, "Unavailable: the account keys could not be read")]
    [InlineData(true, false, OrderRoamState.Synced, 2, "Waiting for the relay")]
    [InlineData(true, true, OrderRoamState.Off, -1, "Syncing…")]
    [InlineData(true, true, OrderRoamState.Waiting, -1, "Waiting for another of your devices")]
    [InlineData(true, true, OrderRoamState.NotFullySynced, -1, "Not fully synced")]
    [InlineData(true, true, OrderRoamState.Synced, 0, "Synced just now")]
    [InlineData(true, true, OrderRoamState.Synced, 2, "Synced 2 min ago")]
    [InlineData(true, true, OrderRoamState.Synced, 125, "Synced 2 h ago")]
    [InlineData(true, true, OrderRoamState.Synced, 3000, "Synced 2 d ago")]
    public void Settings_says_what_the_roaming_is_doing(bool enabled, bool linked, OrderRoamState state, int minutesAgo, string text)
    {
        var now = Make.T0;
        DateTimeOffset? at = minutesAgo < 0 ? null : now.AddMinutes(-minutesAgo);
        Assert.Equal(text, SettingsViewModel.OrderRoamText(enabled, linked, state, at, now));
    }

    [Fact]
    public async Task The_roaming_tells_Settings_when_it_synced_and_when_it_lost_the_relay()
    {
        var a = new Device(time, pulse);
        var changes = 0;
        a.Roaming.Changed += () => changes++;
        a.Roaming.SetEnabled(true);
        a.Connect(records);
        Assert.True(a.Roaming.Linked);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        Assert.Equal(time.GetUtcNow(), a.Roaming.SyncedAt);
        var seen = changes;
        time.Advance(OrderRoaming.PullEvery);
        await Until(() => a.Roaming.SyncedAt == time.GetUtcNow() && changes > seen);
        seen = changes;
        a.Roaming.Disconnected();
        Assert.Equal((false, seen + 1), (a.Roaming.Linked, changes));
    }

    // #8227 review: every settled cycle notifies, a second unchanged NotFullySynced too.
    [Fact]
    public async Task Each_cycle_tells_Settings_even_when_its_state_is_unchanged()
    {
        var a = new Device(time, pulse);
        var changes = 0;
        a.Roaming.Changed += () => changes++;
        a.Roaming.SetEnabled(true);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        records.Answer = () => new("transport", 0, null);
        time.Advance(OrderRoaming.PullEvery);
        await Until(() => a.Roaming.State == OrderRoamState.NotFullySynced);
        var seen = changes;
        time.Advance(OrderRoaming.PullEvery);
        await Until(() => changes > seen);
        Assert.Equal(OrderRoamState.NotFullySynced, a.Roaming.State);
    }
}
