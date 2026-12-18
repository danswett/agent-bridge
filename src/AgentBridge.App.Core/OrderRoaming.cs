using System.Security.Cryptography;
using System.Text;
using AgentBridge.Roster;
using AgentBridge.Transport;

namespace AgentBridge.App.Core;

// The relay's account records (#759 W4), for the keyring and the order record: no relay, or one that
// fails, is the PWA's 'transport' error.
public sealed class RelayAccountRecords(Func<RelayClient?> relay) : IAccountRecords
{
    public Task<RecordResult> GetAsync(string kind, string id) => Call(r => r.RecordGetAsync(kind, id, CancellationToken.None));
    public Task<RecordResult> PutAsync(string kind, string id, long expectedVersion, byte[] body) =>
        Call(r => r.RecordPutAsync(kind, id, expectedVersion, body, CancellationToken.None));

    async Task<RecordResult> Call(Func<RelayClient, Task<AgentBridge.Transport.RecordResult>> call)
    {
        if (relay() is not { } r) { return new("transport", 0, null); }
        try
        {
            var got = await call(r);
            return new(got.Error, got.Version, got.Body);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return new("transport", 0, null); }
    }
}

// The order record, kind order and id p1, rule for rule pwa/js/order-roam.js orderTransport.
public sealed class OrderTransport(IAccountRecords records) : IOrderTransport
{
    public const string Kind = "order", Id = "p1";

    public async Task<OrderGetResult> Get()
    {
        try
        {
            var r = await records.GetAsync(Kind, Id);
            return r.Error switch
            {
                "not-found" => new(OrderTransportStatus.Ok),
                "needs-device-approval" => new(OrderTransportStatus.Waiting),
                null => new(OrderTransportStatus.Ok, r.Version, r.Body),
                _ => new(OrderTransportStatus.Error),
            };
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return new(OrderTransportStatus.Error); }
    }

    public async Task<OrderPutResult> Put(long version, byte[] body)
    {
        try
        {
            var r = await records.PutAsync(Kind, Id, version, body);
            return r.Error switch
            {
                "conflict" => new(OrderTransportStatus.Conflict),
                null => new(OrderTransportStatus.Ok, r.Version),
                _ => new(OrderTransportStatus.Error),
            };
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return new(OrderTransportStatus.Error); }
    }
}

// This device's next counter and the highest seen from each writer, for one epoch (order-records.md §2).
public sealed class OrderFloors(string epoch)
{
    public string Epoch { get; } = epoch;
    public ulong Next { get; set; } = 1;
    public Dictionary<string, ulong> Seen { get; } = [];
}

// pwa/js/order-roam.js orderSealer: the order record's key from the epoch key, and the counter spent before
// the object exists, so no two share one. The clock keeps a device whose floors were cleared ahead.
public sealed class OrderSealer(AccountEpochKey key, string account, string deviceId, OrderFloors floors, TimeProvider clock) : IOrderSealer
{
    readonly byte[] recordKey = AccountKey.DeriveRecordKey(key.EpochKey,
        new AccountKeyContext(account, AccountKeyring.Generation, key.Epoch), OrderTransport.Kind, OrderTransport.Id);
    readonly RecordSealContext context = new(account, OrderTransport.Kind, OrderTransport.Id);
    readonly byte[] writer = Convert.FromHexString(deviceId);
    readonly string me = deviceId.ToLowerInvariant();
    byte[]? lastSealed;

    public Task<byte[]> Seal(string text)
    {
        var counter = Math.Max(Math.Max(floors.Next, floors.Seen.GetValueOrDefault(me) + 1), (ulong)clock.GetUtcNow().ToUnixTimeMilliseconds());
        var fields = RecordSeal.ChainFields(writer, counter, floors.Seen, lastSealed);
        (floors.Next, floors.Seen[me]) = (counter + 1, counter);
        var body = RecordSeal.Seal(recordKey, context, new(Convert.FromHexString(key.Epoch), fields.Writer, fields.Counter, fields.Predecessor), Encoding.UTF8.GetBytes(text));
        lastSealed = body;
        return Task.FromResult(body);
    }

    public Task<string> Open(byte[] body)
    {
        var r = RecordSeal.Open(recordKey, context, body, floors.Seen);
        if (Codec.Hex(r.EpochId) != key.Epoch) { throw new RecordSealException("epoch"); }
        var w = Codec.Hex(r.Writer);
        if (floors.Seen.GetValueOrDefault(w) < r.Counter) { floors.Seen[w] = r.Counter; }
        lastSealed = body;
        return Task.FromResult(new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(r.PlaintextBytes));
    }
}

public sealed class MemoryKeyValueStore : IKeyValueStore
{
    readonly Dictionary<string, byte[]> values = [];
    public Task<byte[]?> GetAsync(string key) => Task.FromResult(values.GetValueOrDefault(key));
    public Task PutAsync(string key, byte[] value) { values[key] = value; return Task.CompletedTask; }
    public Task DeleteAsync(string key) { values.Remove(key); return Task.CompletedTask; }
}

// The keyring's kept values across restarts (#759 W6): one file per key in folder, encrypted to the Windows user
// (DPAPI, CurrentUser) because a value is an epoch key. Elsewhere nothing is written and values last the run.
// A file that cannot be read or decrypted counts as absent: the keyring unwraps the key again from the relay.
public sealed class FileKeyValueStore(string folder) : IKeyValueStore
{
    static readonly byte[] Entropy = "agent-bridge-account-keyring-v1"u8.ToArray();
    readonly MemoryKeyValueStore fallback = new();

    string PathOf(string key) => Path.Combine(folder, Codec.Hex(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16)) + ".key");

    public Task<byte[]?> GetAsync(string key)
    {
        if (!OperatingSystem.IsWindows()) { return fallback.GetAsync(key); }
        try { return Task.FromResult<byte[]?>(ProtectedData.Unprotect(File.ReadAllBytes(PathOf(key)), Entropy, DataProtectionScope.CurrentUser)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException) { return Task.FromResult<byte[]?>(null); }
    }

    public Task PutAsync(string key, byte[] value)
    {
        if (!OperatingSystem.IsWindows()) { return fallback.PutAsync(key, value); }
        var path = PathOf(key);
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(path + ".tmp", ProtectedData.Protect(value, Entropy, DataProtectionScope.CurrentUser));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException) { }
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string key)
    {
        if (!OperatingSystem.IsWindows()) { return fallback.DeleteAsync(key); }
        try { File.Delete(PathOf(key)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return Task.CompletedTask;
    }
}

public enum OrderRoamState { Off, Waiting, Synced, NotFullySynced, Unavailable }

// Your order roams on Windows (#759 W4), rule for rule pwa/js/order-roam-wire.js: on and connected, the
// keyring, then a pull now and every PullEvery, an own edit pushed PushDelay after the last, and what
// arrives drawn only while the list is quiet. Off or signed out forgets the key and the floors. Each account roams
// its own order, only once that account chose it, and off draws this device's own again (SessionOrder.UseAccount, #759 W7). Timers
// fire off the UI thread, so their work goes through post. The relay sends no record-change push yet,
// so OnChanged is not wired: the periodic pull stands in for it.
// Changed fires on the UI thread: every entry point is called there or posted there, and the relay's replies resume
// on its SynchronizationContext (Program.cs), so handlers need not marshal (#8421).
public sealed class OrderRoaming
{
    public static readonly TimeSpan PushDelay = TimeSpan.FromSeconds(1), PullEvery = TimeSpan.FromSeconds(30);

    readonly SessionOrder order;
    readonly TimeProvider time;
    readonly Func<bool> quiet;
    readonly Action redraw;
    readonly Action<Action> post;
    readonly IKeyValueStore kept;
    (IAccountRecords Records, AccountKeyringIdentity? Identity, string? Account)? where;
    string? last;
    HashSet<string> optedIn = [];
    OrderFloors? floors;
    OrderSync? sync;
    int run;
    bool starting, switched;
    ITimer? pushTimer, pullTimer;

    public OrderRoaming(SessionOrder order, TimeProvider time, Func<bool> quiet, Action redraw, Action<Action>? post = null, IKeyValueStore? kept = null)
    {
        (this.order, this.time, this.quiet, this.redraw, this.post, this.kept) = (order, time, quiet, redraw, post ?? (a => a()), kept ?? new MemoryKeyValueStore());
        order.OwnEdited += Edited;
    }

    public bool Enabled { get; private set; }
    public OrderRoamState State { get; private set; }
    public string Line => State switch
    {
        OrderRoamState.Waiting => "Waiting for another of your devices",
        OrderRoamState.NotFullySynced or OrderRoamState.Unavailable => "Not fully synced",
        _ => "",
    };
    public bool Running => pullTimer is not null || pushTimer is not null;
    // For Settings' status line (#759 W5): a relay link to follow, and when the last cycle synced.
    public bool Linked => where is not null;
    public DateTimeOffset? SyncedAt { get; private set; }
    public event Action? Changed;

    // The account this roaming follows: the connected one, kept while reconnecting, none once signed out.
    public string? Account => last;

    // The accounts that chose to sync (#759 W7): it is on only for the account connected, so one account's choice never
    // pulls into or pushes from another's.
    public void SetOptedIn(IEnumerable<string> accounts)
    {
        optedIn = [.. accounts];
        if (Consented() == Enabled) { return; }
        Enabled = !Enabled;
        if (Enabled && where is not null) { _ = Begin(); }
        else if (!Enabled) { End(); Report(OrderRoamState.Off); _ = Stop(); Draw(order.UseAccount(null)); }
        Timers();
        Changed?.Invoke();
    }

    bool Consented() => last is { } a && optedIn.Contains(a);

    // identity is null when there is no device key to give the keyring.
    public void Connected(IAccountRecords records, AccountKeyringIdentity? identity, string? account)
    {
        End();
        if (account != last) { floors = null; }
        (where, last) = ((records, identity, account), account ?? last);
        var on = Consented();
        if (!on) { if (Enabled) { Report(OrderRoamState.Off); } Draw(order.UseAccount(null)); }
        Enabled = on;
        if (account is null || identity is null) { Report(Enabled ? OrderRoamState.Unavailable : OrderRoamState.Off); }
        else if (Enabled) { _ = Begin(); }
        Timers();
        Changed?.Invoke();
    }

    public void Disconnected() { End(); where = null; Timers(); Changed?.Invoke(); }

    public void SignedOut()
    {
        End(); where = null; _ = Stop(); last = null;
        if (Enabled) { Enabled = false; Report(OrderRoamState.Off); Draw(order.UseAccount(null)); }
        Timers(); Changed?.Invoke();
    }

    public void Tick()
    {
        if (sync is { } s) { _ = Settle(s.Pull(), run); }
        else if (Enabled && where is { Account: not null, Identity: not null } && !starting) { _ = Begin(); }
    }

    // The list is quiet (MainViewModel's holds ended): what arrived is drawn now.
    public void Release()
    {
        if (!quiet()) { return; }
        if (switched) { switched = false; redraw(); }
        if (sync is not { } s) { return; }
        try { if (s.ReleaseBatch()) { redraw(); } }
        catch (Exception e) when (e is not OutOfMemoryException) { Report(OrderRoamState.NotFullySynced); }
    }

    // Follows the app's relay link: connected to an account, reconnecting, or signed out.
    public void Follow(RelayFleetLink link, P256KeyPair key)
    {
        RelayClient? now = null;
        void Update()
        {
            if (link is { State: FleetState.Connected, Relay: { } relay, AccountId: { } account })
            {
                if (relay != now) { now = relay; Connected(new RelayAccountRecords(() => link.Relay), IdentityOf(link.DeviceId, key), account); }
            }
            else if (now is not null)
            {
                now = null;
                if (link.State == FleetState.SignedOut) { SignedOut(); } else { Disconnected(); }
            }
        }
        link.Changed += () => post(Update);
        post(Update);
    }

    // Only raw ECDH is asked of the key, never its private half, so a key the TPM keeps serves too (#759 W6).
    internal static AccountKeyringIdentity IdentityOf(string deviceId, P256KeyPair key) => new(deviceId, key.Public, key.Dh);

    async Task Begin()
    {
        if (where is not { Account: { } account, Identity: { } identity, Records: var records }) { return; }
        // Only the account's own order roams under it: never one kept for another account, nor this device's own (#759 W7).
        Draw(order.UseAccount(account));
        var mine = ++run;
        // Every relay and storage step checks it is still this start's: one turned off, signed out or switched meanwhile
        // publishes nothing and keeps no key (pwa/js/order-roam-wire.js #begin). The relay link follows the next account.
        void Mine() { if (mine != Volatile.Read(ref run)) { throw new OperationCanceledException("stale"); } }
        (records, var keep) = (new GuardedRecords(records, Mine), new GuardedStore(kept, Mine));
        starting = true;
        AccountKeyringPull got;
        try { got = await new AccountKeyring(records, identity, account, keep).PullAsync(); }
        catch (Exception e) when (e is not OutOfMemoryException) { got = new(AccountKeyringState.Unavailable, null, "keyring"); }
        if (mine != run) { return; }
        starting = false;
        if (got is not { State: AccountKeyringState.Ready, Key: { } epochKey })
        {
            Report(got.State == AccountKeyringState.Waiting ? OrderRoamState.Waiting : OrderRoamState.Unavailable);
            return;
        }
        if (floors?.Epoch != epochKey.Epoch) { floors = new(epochKey.Epoch); }
        sync = new(new OrderTransport(records), new OrderSealer(epochKey, account, identity.DeviceId, floors, time), order.SyncStore(), time);
        await Settle(sync.Pull(), mine);
    }

    async Task Settle(Task<OrderSyncResult> cycle, int mine)
    {
        OrderSyncResult r;
        try { r = await cycle; }
        catch (Exception e) when (e is not OutOfMemoryException) { r = new(OrderSyncState.NotFullySynced); }
        if (mine != run) { return; }
        var state = r.State switch
        {
            OrderSyncState.Synced => OrderRoamState.Synced,
            OrderSyncState.Waiting => OrderRoamState.Waiting,
            _ => OrderRoamState.NotFullySynced,
        };
        if (state == OrderRoamState.Synced) { SyncedAt = time.GetUtcNow(); }
        Report(state, again: state == OrderRoamState.Synced);
        Release();
    }

    // A switched order is drawn, like what arrives, once the list is quiet.
    void Draw(bool changed)
    {
        switched |= changed;
        Release();
    }

    void Edited()
    {
        if (sync is null) { return; }
        pushTimer?.Dispose();
        pushTimer = time.CreateTimer(_ => post(() =>
        {
            pushTimer?.Dispose();
            pushTimer = null;
            if (sync is { } s) { _ = Settle(s.Push(), run); }
        }), null, PushDelay, Timeout.InfiniteTimeSpan);
    }

    void End()
    {
        run++;
        (starting, sync) = (false, null);
        pushTimer?.Dispose();
        pushTimer = null;
    }

    sealed class GuardedRecords(IAccountRecords records, Action mine) : IAccountRecords
    {
        public Task<RecordResult> GetAsync(string kind, string id) { mine(); return records.GetAsync(kind, id); }
        public Task<RecordResult> PutAsync(string kind, string id, long expectedVersion, byte[] body) { mine(); return records.PutAsync(kind, id, expectedVersion, body); }
    }

    sealed class GuardedStore(IKeyValueStore store, Action mine) : IKeyValueStore
    {
        public Task<byte[]?> GetAsync(string key) { mine(); return store.GetAsync(key); }
        public Task PutAsync(string key, byte[] value) { mine(); return store.PutAsync(key, value); }
        public Task DeleteAsync(string key) { mine(); return store.DeleteAsync(key); }
    }

    async Task Stop()
    {
        floors = null;
        if (last is { } account) { await kept.DeleteAsync(AccountKeyring.StoreKey(account)); }
    }

    void Timers()
    {
        var want = Enabled && where is not null;
        if (want && pullTimer is null) { pullTimer = time.CreateTimer(_ => post(Tick), null, PullEvery, PullEvery); }
        else if (!want && pullTimer is not null) { pullTimer.Dispose(); pullTimer = null; }
    }

    void Report(OrderRoamState state, bool again = false)
    {
        if (state == State && !again) { return; }
        State = state;
        Changed?.Invoke();
    }
}
