using System.Collections.Concurrent;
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
        public int Calls, OrderPuts, FailOrderPuts, FailWrapPuts, GetsStarted, GetsDone, OrderGetCount;
        public Func<RecordResult>? Answer;
        public TaskCompletionSource? Hold, PutHold, WrapGetHold;
        public TaskCompletionSource? HoldNext;  // only the next get waits for it
        public int ManifestPutsStarted, WrapGetsStarted;
        public List<TaskCompletionSource<RecordResult>>? OrderGets;
        public async Task<RecordResult> GetAsync(string kind, string id)
        {
            Interlocked.Increment(ref GetsStarted);
            if (kind == "order") { Interlocked.Increment(ref OrderGetCount); }
            try
            {
                Calls++;
                if (HoldNext is { } next) { HoldNext = null; pulse.Fire(); await next.Task; }
                if (Hold is { } hold) { pulse.Fire(); await hold.Task; }
                if (kind == AccountKeyring.KeywrapKind)
                {
                    Interlocked.Increment(ref WrapGetsStarted);
                    if (WrapGetHold is { } wrapHold) { pulse.Fire(); await wrapHold.Task; }
                }
                if (kind == "order" && OrderGets is { } gets) { TaskCompletionSource<RecordResult> g = new(); gets.Add(g); pulse.Fire(); return await g.Task; }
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

        public Device(TimeProvider time, Pulse pulse, string? bound = Account, Action<Action>? post = null, Func<IKeyValueStore, IKeyValueStore>? kept = null)
        {
            var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var p = key.ExportParameters(false);
            Identity = new(Codec.Hex(SHA256.HashData([4, .. p.Q.X!, .. p.Q.Y!]).AsSpan(0, 16)), key);
            Order.UseAccount(bound);
            Order.Arrange(List);
            Roaming = new(Order, time, () => { Asked++; return Quiet; }, () => { Redraws++; pulse.Fire(); }, post, kept?.Invoke(Kept) ?? Kept);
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

        // The order record as the relay holds it for account, opened with that account's key.
        public async Task<string> Uploaded(Records records, string account)
        {
            var key = (await new AccountKeyring(records, Identity, account, Kept).PullAsync()).Key!;
            return await new OrderSealer(key, account, Identity.DeviceId, new(key.Epoch), TimeProvider.System).Open(records.Rows["order/p1"].Body);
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

    // The app's UI thread: one thread whose SynchronizationContext posts back to it, as Program.cs's DispatcherQueue one does.
    sealed class UiThread : SynchronizationContext, IDisposable
    {
        readonly BlockingCollection<Action> queue = new();
        readonly Thread thread;
        public UiThread()
        {
            thread = new(() => { SetSynchronizationContext(this); foreach (var a in queue.GetConsumingEnumerable()) { a(); } }) { IsBackground = true };
            thread.Start();
        }
        public int Id => thread.ManagedThreadId;
        public void Enqueue(Action a) => queue.Add(a);
        public override void Post(SendOrPostCallback d, object? state) => queue.Add(() => d(state));
        public Task Run(Action a)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.Add(() => { try { a(); done.SetResult(); } catch (Exception e) { done.SetException(e); } });
            return done.Task;
        }
        public void Dispose() => queue.CompleteAdding();
    }

    readonly FakeTimeProvider time = new();
    readonly Pulse pulse = new();
    readonly Records records;

    public OrderRoamingTests() => records = new(pulse);

    // Settings' status line binds to Changed (#8421): the relay answering and the pull timer firing on other threads
    // still raise it on the UI thread.
    [Fact]
    public async Task Changed_fires_on_the_ui_thread_when_the_relay_and_the_timer_are_elsewhere()
    {
        using var ui = new UiThread();
        var threads = new ConcurrentQueue<int>();
        var hold = records.Hold = new();
        Device a = null!;
        await ui.Run(() =>
        {
            a = new Device(time, pulse, post: ui.Enqueue);
            a.Roaming.Changed += () => threads.Enqueue(Environment.CurrentManagedThreadId);
            a.Roaming.SetOptedIn([Account]);
            a.Connect(records);
        });
        await Task.Run(hold.SetResult);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        // A barrier on the UI thread: every callback the relay's answers posted has run before the count is taken,
        // so only the timer's cycle can raise it.
        await ui.Run(() => { });
        var synced = threads.Count;
        await Task.Run(() => time.Advance(OrderRoaming.PullEvery));
        await Until(() => threads.Count > synced);
        await ui.Run(() => { });
        Assert.All(threads, id => Assert.Equal(ui.Id, id));
    }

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
        b.Roaming.SetOptedIn([Account]);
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
        a.Roaming.SetOptedIn([Account]);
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
        a.Roaming.SetOptedIn([Account]);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        time.Advance(OrderRoaming.PullEvery - TimeSpan.FromMilliseconds(500));
        a.Order.SetPinned(K("b"), true);
        var (gets, puts) = (records.OrderGetCount, records.OrderPuts);
        time.Advance(TimeSpan.FromMilliseconds(600)); // the 30s pull falls inside the edit's debounce
        await a.Roaming.Ticked.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(puts, records.OrderPuts);
        time.Advance(TimeSpan.FromMilliseconds(400)); // the debounce ends: the push runs
        await Until(() => records.OrderPuts > puts && records.GetsStarted == records.GetsDone);
        // Only the push read and wrote: a pull inside the debounce would have published the edit early.
        Assert.Equal((1, puts + 1), (records.OrderGetCount - gets, records.OrderPuts));
    }

    [Fact]
    public async Task What_arrives_waits_while_the_list_is_held_and_is_drawn_at_release()
    {
        Device a = new(time, pulse), b = new(time, pulse);
        await a.Keyring(records); await b.Keyring(records); await a.Keyring(records);
        a.Roaming.SetOptedIn([Account]); b.Roaming.SetOptedIn([Account]);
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
        a.Roaming.SetOptedIn([Account]);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        a.Order.SetPinned(K("b"), true);
        Assert.True(a.HoldsKey && a.Roaming.Running);
        if (signOut) { a.Roaming.SignedOut(); } else { a.Roaming.SetOptedIn([]); }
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
        a.Roaming.SetOptedIn([Account]);
        a.Connect(records);
        await Until(() => records.WrapGetsStarted > 0);
        if (signOut) { a.Roaming.SignedOut(); } else { a.Roaming.SetOptedIn([]); }
        records.WrapGetHold = null;
        h.SetResult();
        await Until(() => records.GetsStarted == records.GetsDone);
        Assert.True(a.HoldsKey);
        Assert.False(records.Rows.ContainsKey($"{AccountKeyring.KeywrapKind}/{a.Identity.DeviceId}"));
        a.Roaming.SetOptedIn([Account]);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        Assert.True(records.Rows.ContainsKey($"{AccountKeyring.KeywrapKind}/{a.Identity.DeviceId}"));
        if (signOut) { a.Roaming.SignedOut(); } else { a.Roaming.SetOptedIn([]); }
        Assert.False(a.HoldsKey);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Off_or_sign_out_after_the_creators_own_wrap_failed_keeps_the_key(bool signOut)
    {
        var a = new Device(time, pulse);
        records.FailWrapPuts = 1;
        a.Roaming.SetOptedIn([Account]);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        Assert.False(records.Rows.ContainsKey($"{AccountKeyring.KeywrapKind}/{a.Identity.DeviceId}"));
        if (signOut) { a.Roaming.SignedOut(); } else { a.Roaming.SetOptedIn([]); }
        Assert.True(a.HoldsKey);
        var b = new Device(time, pulse);
        Assert.Equal(AccountKeyringState.Waiting, (await b.Keyring(records)).State);
        a.Roaming.SetOptedIn([Account]);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        Assert.True(records.Rows.ContainsKey($"{AccountKeyring.KeywrapKind}/{a.Identity.DeviceId}"));
    }

    // #8242 review: signing out turns roaming off but switches nothing; only turning sync off draws this device's own order.
    [Fact]
    public async Task Signing_out_keeps_the_accounts_order_drawn_and_turning_off_draws_the_local_one()
    {
        var a = new Device(time, pulse);
        a.Roaming.SetOptedIn([Account]);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        var group = a.Order.Groups.Create("Private");
        a.Order.Groups.SetGroup(K("b"), group);
        a.Roaming.SignedOut();
        Assert.Equal((false, OrderRoamState.Off, Account, group), (a.Roaming.Enabled, a.Roaming.State, a.Order.Account, a.Order.Groups.GroupOf(K("b"))));

        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        a.Roaming.SetOptedIn([]);
        Assert.Equal(((string?)null, (string?)null), (a.Order.Account, a.Order.Groups.GroupOf(K("b"))));
    }

    // #8427 review: turning back on over the same connection starts afresh, not behind the ended run's guard.
    [Fact]
    public async Task Turning_back_on_over_the_same_connection_syncs_again()
    {
        var a = new Device(time, pulse);
        a.Roaming.SetOptedIn([Account]);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        a.Roaming.SetOptedIn([]);
        a.Roaming.SetOptedIn([Account]);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        var puts = records.OrderPuts;
        a.Order.SetPinned(K("b"), true);
        time.Advance(TimeSpan.FromSeconds(2));
        await Until(() => records.OrderPuts > puts);
        Assert.True(a.HoldsKey);
    }

    // #8421: the relay link follows the next account, so a start still in flight when roaming ends must reach neither the
    // relay nor the kept key (pwa/js/order-roam-wire.js #begin's guard).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_start_still_in_flight_when_roaming_ends_publishes_nothing_and_keeps_no_key(bool signOut)
    {
        var a = new Device(time, pulse);
        a.Roaming.SetOptedIn([Account]);
        var hold = records.HoldNext = new(TaskCreationOptions.RunContinuationsAsynchronously);
        a.Connect(records);
        var started = a.Roaming.Started;
        Assert.Equal(1, records.Calls);
        if (signOut) { a.Roaming.SignedOut(); } else { a.Roaming.Connected(records, a.Identity, "67890"); }
        hold.SetResult();
        await started;
        Assert.Equal((1, 0, false), (records.Calls, records.Rows.Count, a.HoldsKey));
    }

    // Copilot review (#8427): a key write already under way when roaming ends must not leave the forgotten key kept.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_key_write_under_way_when_roaming_ends_leaves_no_key_kept(bool signOut)
    {
        HeldPuts? held = null;
        var a = new Device(time, pulse, kept: k => held = new HeldPuts(k));
        a.Roaming.SetOptedIn([Account]);
        a.Connect(records);
        var started = a.Roaming.Started;
        await Until(() => held!.Waiting);
        if (signOut) { a.Roaming.SignedOut(); } else { a.Roaming.Connected(records, a.Identity, "67890"); }
        held!.Release.SetResult();
        await started;
        Assert.False(a.HoldsKey);
    }

    // The creator's manifest names it the only holder before its key is written for good: a start that ends during
    // that write must keep the key, or the account is left with a manifest no device can open (#8200's P1).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_creators_key_write_under_way_after_its_manifest_landed_keeps_the_key_when_roaming_ends(bool signOut)
    {
        HeldPuts? held = null;
        var a = new Device(time, pulse, kept: k => held = new HeldPuts(k, v => v.Length == 48));
        a.Roaming.SetOptedIn([Account]);
        a.Connect(records);
        var started = a.Roaming.Started;
        await Until(() => held!.Waiting);
        Assert.True(records.Rows.ContainsKey($"{AccountKeyring.ManifestKind}/{AccountKeyring.ManifestId}"));
        if (signOut) { a.Roaming.SignedOut(); } else { a.Roaming.Connected(records, a.Identity, "67890"); }
        held!.Release.SetResult();
        await started;
        Assert.True(a.HoldsKey);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        Assert.True(records.Rows.ContainsKey($"{AccountKeyring.KeywrapKind}/{a.Identity.DeviceId}"));
    }

    sealed class HeldPuts(IKeyValueStore inner, Func<byte[], bool>? when = null) : IKeyValueStore
    {
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Waiting;
        public Task<byte[]?> GetAsync(string key) => inner.GetAsync(key);
        public async Task PutAsync(string key, byte[] value)
        {
            if (when?.Invoke(value) ?? true) { Waiting = true; await Release.Task; }
            await inner.PutAsync(key, value);
        }
        public Task DeleteAsync(string key) => inner.DeleteAsync(key);
    }

    // #759 W7: a switch to another opted-in account whose device key is not available yet still leaves the first one's order.
    [Fact]
    public async Task A_switch_to_an_opted_in_account_without_its_identity_still_hides_the_previous_accounts_order()
    {
        var a = new Device(time, pulse);
        a.Roaming.SetOptedIn([Account, "67890"]);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        a.Order.Groups.SetGroup(K("b"), a.Order.Groups.Create("Private"));
        a.Roaming.Connected(new Records(pulse), null, "67890");
        Assert.Equal((true, OrderRoamState.Unavailable, "67890"), (a.Roaming.Enabled, a.Roaming.State, a.Order.Account));
        Assert.Empty(a.Order.Groups.Items);
    }

    // #8242 review: turning sync on while reconnecting or before the device key is available still selects the account's slot,
    // so what is edited then is not left in the local one and lost from view when the reconnect lands.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Turning_on_without_a_device_key_or_while_reconnecting_selects_the_accounts_slot(bool reconnecting)
    {
        var a = new Device(time, pulse);
        if (reconnecting) { a.Connect(records); a.Roaming.Disconnected(); } else { a.Roaming.Connected(records, null, Account); }
        Assert.Null(a.Order.Account);
        a.Roaming.SetOptedIn([Account]);
        Assert.Equal((true, Account), (a.Roaming.Enabled, a.Order.Account));
        var group = a.Order.Groups.Create("Private");
        a.Order.Groups.SetGroup(K("b"), group);
        a.Roaming.Connected(records, reconnecting ? a.Identity : null, Account);
        Assert.Equal((Account, group), (a.Order.Account, a.Order.Groups.GroupOf(K("b"))));
    }

    // #759 W7: signing in to another account on this profile never uploads the first one's order under it.
    [Fact]
    public async Task Another_account_never_gets_this_accounts_order_and_it_comes_back_with_its_account()
    {
        var a = new Device(time, pulse);
        a.Roaming.SetOptedIn([Account]);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        var group = a.Order.Groups.Create("Private");
        a.Order.Groups.SetGroup(K("b"), group);
        a.Order.SetPinned(K("c"), true);
        var puts = records.OrderPuts;
        time.Advance(OrderRoaming.PushDelay);
        await Until(() => records.OrderPuts > puts);

        // Straight to another account, which has not chosen to sync: nothing reaches its relay and the switch reads off for it.
        Records other = new(pulse);
        a.Roaming.Connected(other, a.Identity, "67890");
        a.Order.SetPinned(K("a"), true);
        time.Advance(OrderRoaming.PullEvery * 2);
        await Task.Delay(50);
        Assert.Equal((false, OrderRoamState.Off, false, 0), (a.Roaming.Enabled, a.Roaming.State, a.Roaming.Running, other.Calls));
        Assert.Empty(a.Order.Groups.Items);

        a.Roaming.SetOptedIn([Account, "67890"]);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        Assert.Empty(a.Order.Groups.Items);
        var x = SessionOrder.KeyOf("h2", "x");
        a.Order.Arrange([new("h2", Make.Session("x", updated: Make.T0))]);
        puts = other.OrderPuts;
        a.Order.SetPinned(x, true);
        time.Advance(OrderRoaming.PushDelay);
        await Until(() => other.OrderPuts > puts);
        var uploaded = await a.Uploaded(other, "67890");
        Assert.Contains("h2", uploaded);
        Assert.DoesNotContain("h1", uploaded);
        Assert.DoesNotContain("Private", uploaded);
        Assert.DoesNotContain(group, uploaded);

        a.Roaming.SignedOut();
        Assert.False(a.Roaming.Enabled);
        a.Connect(records);
        Assert.True(a.Roaming.Enabled);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        Assert.Equal(("Private", group, true, false), (Assert.Single(a.Order.Groups.Items).Name, a.Order.Groups.GroupOf(K("b")), a.Order.IsPinned(K("c")), a.Order.IsPinned(x)));
        Assert.DoesNotContain("h2", await a.Uploaded(records, Account));
    }

    // A cycle still in flight when the account switches must not read or stage the next account's registers.
    [Fact]
    public void A_sync_store_made_for_one_account_refuses_another()
    {
        var o = new SessionOrder(null);
        o.UseAccount(Account);
        var store = o.SyncStore();
        var text = store.Read();
        o.UseAccount("67890");
        Assert.Equal("account", Assert.Throws<OrderRecordException>(store.Read).Code);
        Assert.Equal("account", Assert.Throws<OrderRecordException>(() => store.Write(text)).Code);
    }

    // Collapse is the device's, so a group set aside with its account keeps it; only deleting the group drops it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_collapsed_group_stays_collapsed_across_an_account_switch(bool reload)
    {
        var folder = Path.Combine(Path.GetTempPath(), "ab-collapse-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(folder, "order.json");
        try
        {
            var o = new SessionOrder(file);
            o.UseAccount(Account);
            var (work, gone) = (o.Groups.Create("Work"), o.Groups.Create("Gone"));
            o.SetGroupCollapsed(work, true);
            o.SetGroupCollapsed(gone, true);
            o.UseAccount("67890");
            if (reload) { o = new SessionOrder(file); }
            o.UseAccount(Account);
            Assert.True(o.IsGroupCollapsed(work));
            o.Groups.Delete(gone);
            o.UseAccount("67890");
            var kept = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!["collapsedGroups"]!.AsArray().Select(n => (string)n!);
            Assert.Equal([work], kept);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    // An order kept before roaming knew accounts may be anyone's who used this profile: it stays on this device.
    [Fact]
    public async Task An_order_kept_before_roaming_knew_accounts_is_never_uploaded_and_is_drawn_again_when_off()
    {
        var a = new Device(time, pulse, bound: null);
        a.Order.SetPinned(K("b"), true);
        a.Roaming.SetOptedIn([Account]);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        Assert.Equal(("|a,b,c", 1), (a.View(), a.Redraws));
        var puts = records.OrderPuts;
        a.Order.SetPinned(K("c"), true);
        time.Advance(OrderRoaming.PushDelay);
        await Until(() => records.OrderPuts > puts);
        var uploaded = await a.Uploaded(records, Account);
        Assert.Contains("\"0\\nc\"", uploaded);
        Assert.DoesNotContain("\\nb", uploaded);
        a.Roaming.SetOptedIn([]);
        Assert.Equal(("b|a,c", 2), (a.View(), a.Redraws));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_first_create_whose_put_lands_after_off_or_sign_out_is_kept(bool signOut)
    {
        var a = new Device(time, pulse);
        var h = records.PutHold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        a.Roaming.SetOptedIn([Account]);
        a.Connect(records);
        await Until(() => records.ManifestPutsStarted > 0);
        if (signOut) { a.Roaming.SignedOut(); } else { a.Roaming.SetOptedIn([]); }
        records.PutHold = null;
        h.SetResult();
        await Until(() => records.Rows.ContainsKey($"{AccountKeyring.ManifestKind}/{AccountKeyring.ManifestId}"));
        a.Roaming.SetOptedIn([Account]);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
    }

    [Fact]
    public async Task A_push_whose_put_failed_is_retried_on_the_next_pull()
    {
        var a = new Device(time, pulse);
        a.Roaming.SetOptedIn([Account]);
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
        a.Roaming.SetOptedIn([Account]);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        b.Roaming.SetOptedIn([Account]);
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

    // #8242 review: the relay compared, the account taken and the records' relay are one read of the link, so a switch
    // between reads never binds one connection's records under another's account.
    [Fact]
    public void Following_the_link_takes_the_relay_and_account_from_one_read()
    {
        var a = new Device(time, pulse);
        object one = new(), two = new();
        var reads = 0;
        object? bound = null;
        a.Roaming.Follow(() => FleetState.Connected, () => ++reads == 1 ? (one, "1") : (two, "2"), r => { bound = r; return records; },
            () => a.Identity, _ => { });
        Assert.Equal((one, "1"), (bound, a.Roaming.Account));
    }

    // A switch between reading the relay and its account is read again, so the pair is always one connection's.
    [Fact]
    public void A_switch_between_reading_the_relay_and_its_account_is_read_again()
    {
        object one = new(), two = new();
        var relays = new Queue<object?>([one, two, two, two]);
        var accounts = new Queue<string?>(["2", "2"]);
        Assert.Equal((two, "2"), OrderRoaming.Connection(() => relays.Dequeue(), () => accounts.Dequeue()));
        Assert.Equal<(object?, string?)>((null, null), OrderRoaming.Connection<object>(() => null, () => "gone"));
    }

    [Fact]
    public async Task Signing_out_after_the_link_dropped_still_forgets_the_key()
    {
        var a = new Device(time, pulse);
        a.Roaming.SetOptedIn([Account]);
        var relay = new object();
        void Saw(FleetState s) => a.Roaming.Saw(s, s == FleetState.Connected ? relay : null, s == FleetState.Connected ? Account : null, () => (records, a.Identity));
        Saw(FleetState.Connected);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        Saw(FleetState.Connecting);
        Assert.True(a.HoldsKey);
        Saw(FleetState.SignedOut);
        await Until(() => !a.HoldsKey);
        Assert.Equal(((string?)null, false, OrderRoamState.Off, Account, false), (a.Roaming.Account, a.Roaming.Enabled, a.Roaming.State, a.Order.Account, a.Roaming.Running));
    }

    // #9985 item 9: a poll while the last is still in flight waits for it, so a cycle that keeps timing out is reported.
    [Fact]
    public async Task A_poll_while_the_last_is_in_flight_lets_its_failure_be_reported()
    {
        var a = new Device(time, pulse);
        a.Roaming.SetOptedIn([Account]);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        var gets = records.OrderGets = [];
        time.Advance(OrderRoaming.PullEvery);
        await Until(() => gets.Count == 1);
        time.Advance(OrderRoaming.PullEvery);
        await Task.Delay(50);
        gets[0].SetResult(new("transport", 0, null));
        await Until(() => a.Roaming.State == OrderRoamState.NotFullySynced);
        foreach (var g in gets.ToArray()) { g.TrySetResult(new("transport", 0, null)); }
    }

    // #9985 item 1: each link change is read when it happens, so a sign-out and a reconnect queued together still forget the key.
    [Fact]
    public async Task A_sign_out_and_a_reconnect_queued_together_still_forget_the_key()
    {
        var queue = new Queue<Action>();
        void Drain() { while (queue.TryDequeue(out var next)) { next(); } }
        var a = new Device(time, pulse, post: queue.Enqueue);
        a.Roaming.SetOptedIn([Account]);
        var (state, relay, account) = (FleetState.Connected, (object?)new object(), (string?)Account);
        Action? changed = null;
        a.Roaming.Follow(() => state, () => (relay, account), _ => records, () => a.Identity, h => changed = h);
        Drain();
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        (state, relay, account) = (FleetState.SignedOut, null, null);
        changed!();
        (state, relay, account) = (FleetState.Connected, new object(), "67890");
        changed();
        Drain();
        await Until(() => !a.HoldsKey);
    }

    // #9985 item 2: the roaming's keyring passes take the kept store's gate, the one any other pass over it takes.
    [Fact]
    public async Task A_roaming_keyring_pass_holds_the_kept_stores_gate()
    {
        var a = new Device(time, pulse);
        a.Roaming.SetOptedIn([Account]);
        var hold = records.Hold = new();
        a.Connect(records);
        Assert.Equal(1, AccountKeyring.GatesHeld(a.Kept));
        records.Hold = null;
        hold.SetResult();
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        Assert.Equal(0, AccountKeyring.GatesHeld(a.Kept));
    }

    // #9985 item 8: a key only this device may hold (a staged create, or one whose own wrap never landed) survives sign-out.
    // A wrap already on the relay that is not of this key (stale or malformed) backs nothing either.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Signing_out_keeps_a_key_no_wrap_yet_backs(bool staged, bool stale)
    {
        var a = new Device(time, pulse);
        a.Roaming.SetOptedIn([Account]);
        if (stale) { records.Rows[$"{AccountKeyring.KeywrapKind}/{a.Identity.DeviceId}"] = (1, new byte[163]); }
        if (staged)
        {
            await a.Kept.PutAsync(AccountKeyring.StoreKey(Account), [.. new byte[48], 1]);
            records.Hold = new();
            a.Connect(records);
        }
        else
        {
            records.FailWrapPuts = 1;
            a.Connect(records);
            await Until(() => a.Roaming.State == OrderRoamState.Synced);
        }
        a.Roaming.SignedOut();
        await Task.Delay(50);
        Assert.True(a.HoldsKey);
        records.Hold?.TrySetResult();
    }

    // Q24 P1 (#8242): a wrap proved by one connection's or pass's keyring is not inherited by the next. A reconnect on the same
    // account, or a later pass, that finds its own wrap gone and fails to put it back keeps the key at sign-out.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_wrap_proved_earlier_does_not_let_a_later_pass_that_failed_to_wrap_forget_the_key(bool reconnect)
    {
        var a = new Device(time, pulse);
        a.Roaming.SetOptedIn([Account]);
        a.Connect(records);
        await Until(() => a.Roaming.State == OrderRoamState.Synced);
        Assert.True(records.Rows.Remove($"{AccountKeyring.KeywrapKind}/{a.Identity.DeviceId}"));
        records.FailWrapPuts = 1;
        if (reconnect) { a.Connect(records); }
        else { time.Advance(OrderRoaming.PullEvery); }
        await Until(() => records.FailWrapPuts == 0);
        await Task.Delay(100);
        a.Roaming.SignedOut();
        await Task.Delay(50);
        Assert.True(a.HoldsKey);
    }

    [Fact]
    public async Task What_arrived_before_a_reconnect_is_still_drawn_at_release()
    {
        Device a = new(time, pulse), b = new(time, pulse);
        await a.Keyring(records); await b.Keyring(records); await a.Keyring(records);
        a.Roaming.SetOptedIn([Account]); b.Roaming.SetOptedIn([Account]);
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
        a.Roaming.SetOptedIn([Account]); b.Roaming.SetOptedIn([Account]);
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

    // What arrived while the list was held stays staged with its account through a switch away and back, and is drawn at release.
    [Fact]
    public async Task What_was_staged_before_switching_away_and_back_is_drawn_at_release()
    {
        Device a = new(time, pulse), b = new(time, pulse);
        await a.Keyring(records); await b.Keyring(records); await a.Keyring(records);
        a.Roaming.SetOptedIn([Account]); b.Roaming.SetOptedIn([Account]);
        a.Connect(records); b.Connect(records);
        await Until(() => (a.Roaming.State, b.Roaming.State) == (OrderRoamState.Synced, OrderRoamState.Synced));
        var puts = records.OrderPuts;
        a.Order.SetPinned(K("b"), true);
        time.Advance(OrderRoaming.PushDelay);
        await Until(() => records.OrderPuts == puts + 1);
        b.Quiet = false;
        time.Advance(OrderRoaming.PullEvery);
        await Until(() => b.Order.SyncStore().Staged);
        b.Roaming.Connected(records, b.Identity, "67890");
        Assert.Null(b.Order.Account);
        var calls = records.Calls;
        b.Connect(records);
        await Until(() => records.Calls > calls && b.Roaming.State == OrderRoamState.Synced);
        Assert.Equal("|a,b,c", b.View());
        b.Quiet = true;
        var redraws = b.Redraws;
        b.Roaming.Release();
        Assert.Equal(("b|a,c", redraws + 1), (b.View(), b.Redraws));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_keyring_reply_that_lands_after_turning_off_keeps_no_key(bool signOut)
    {
        var a = new Device(time, pulse);
        a.Roaming.SetOptedIn([Account]);
        var hold = records.Hold = new();
        a.Connect(records);
        if (signOut) { a.Roaming.SignedOut(); } else { a.Roaming.SetOptedIn([]); }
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
        a.Roaming.SetOptedIn([Account]);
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
        var order = new SessionOrder(null);
        order.UseAccount(Account);
        var b = new OrderRoaming(order, time, () => true, () => pulse.Fire(), kept: new MemoryKeyValueStore());
        b.Changed += pulse.Fire;
        b.SetOptedIn([Account]);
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
        a.Roaming.SetOptedIn([Account]);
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
        a.Roaming.SetOptedIn([Account]);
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
