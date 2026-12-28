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
    (byte[] Body, ulong Counter)? unconfirmed;

    // Spends the counter (Next) but leaves the replay floor (Seen) alone until the put commits, so a
    // failed put leaves the relay's older record readable.
    public Task<byte[]> Seal(string text)
    {
        var counter = Math.Max(Math.Max(floors.Next, floors.Seen.GetValueOrDefault(me) + 1), (ulong)clock.GetUtcNow().ToUnixTimeMilliseconds());
        var fields = RecordSeal.ChainFields(writer, counter, floors.Seen, lastSealed);
        floors.Next = counter + 1;
        var body = RecordSeal.Seal(recordKey, context, new(Convert.FromHexString(key.Epoch), fields.Writer, fields.Counter, fields.Predecessor), Encoding.UTF8.GetBytes(text));
        (lastSealed, unconfirmed) = (body, (body, counter));
        return Task.FromResult(body);
    }

    // The relay committed body: if this device sealed it, its counter is now the floor.
    public void Committed(byte[] body)
    {
        if (unconfirmed is not { } u || !u.Body.AsSpan().SequenceEqual(body)) { return; }
        unconfirmed = null;
        if (floors.Seen.GetValueOrDefault(me) < u.Counter) { floors.Seen[me] = u.Counter; }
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
// arrives drawn only while the list is quiet. Off or signed out forgets the floors, and the key once its own wrap backs it. Each account roams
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
    bool starting, serving, switched;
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
    // The latest start, so a test can wait for one that was ended meanwhile to finish.
    internal Task Started { get; private set; } = Task.CompletedTask;

    // The account this roaming follows: the connected one, kept while reconnecting, none once signed out.
    public string? Account => last;

    // The accounts that chose to sync (#759 W7): it is on only for the account connected, so one account's choice never
    // pulls into or pushes from another's.
    public void SetOptedIn(IEnumerable<string> accounts)
    {
        optedIn = [.. accounts];
        if (Consented() == Enabled) { return; }
        Enabled = !Enabled;
        if (Enabled)
        {
            // The opted-in account's own slot is drawn even without a device key or while reconnecting (as Connected does).
            Draw(order.UseAccount(last));
            if (where is { Account: not null, Identity: not null }) { Started = Begin(); }
            else if (where is not null) { Report(OrderRoamState.Unavailable); }
        }
        else { End(); Report(OrderRoamState.Off); _ = Stop(); Draw(order.UseAccount(null)); }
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
        if (account is null || identity is null)
        {
            // An opted-in account's own slot is drawn even before its key is available, never the previous account's.
            if (Enabled && account is not null) { Draw(order.UseAccount(account)); }
            Report(Enabled ? OrderRoamState.Unavailable : OrderRoamState.Off);
        }
        else if (Enabled) { Started = Begin(); }
        Timers();
        Changed?.Invoke();
    }

    public void Disconnected() { End(); where = null; Timers(); Changed?.Invoke(); }

    public void SignedOut()
    {
        End(); where = null; _ = Stop(); last = null;
        // Signing out switches nothing: the account's order stays drawn and comes back with it; only turning sync off draws the local one.
        if (Enabled) { Enabled = false; Report(OrderRoamState.Off); }
        Timers(); Changed?.Invoke();
    }

    // The last periodic pull's cycle, so a test can await it settling.
    internal Task Ticked { get; private set; } = Task.CompletedTask;

    public void Tick()
    {
        // One poll at a time: a pull queued behind the last would loop it and hide that cycle's failure.
        // A pending edit's push pulls first, so the periodic pull waits for it: pulling now would
        // publish the edit before its debounce.
        if (sync is { } s)
        {
            if (pushTimer is null && (polling is null || polling.IsCompleted)) { polling = Settle(s.Pull(), run); }
            Ticked = pushTimer is null ? polling ?? Task.CompletedTask : Task.CompletedTask;
            _ = Serve(run);
        }
        else if (Enabled && where is { Account: not null, Identity: not null } && !starting) { Started = Begin(); }
    }

    // The list is quiet (MainViewModel's holds ended): what arrived is drawn now. A record staged
    // before a reconnect or restart is drawn too: the store keeps it, whichever OrderSync wrote it.
    public void Release()
    {
        if (!quiet()) { return; }
        var drew = switched;
        switched = false;
        try
        {
            if (sync?.ReleaseBatch() == true) { drew = true; }
            else if (order.SyncStore() is { Staged: true } store)
            {
                var text = store.Read();
                OrderRecord.ParseOrder(text);
                store.ApplyBatch(text);
                drew = true;
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { Report(OrderRoamState.NotFullySynced); }
        if (drew) { redraw(); }
    }

    // Follows the app's relay link: connected to an account, reconnecting, or signed out.
    public void Follow(RelayFleetLink link, P256KeyPair key) =>
        Follow<RelayClient>(() => link.State, () => Connection(() => link.Relay, () => link.AccountId), relay => new RelayAccountRecords(() => relay),
            () => IdentityOf(link.DeviceId, key), h => link.Changed += h);

    // The relay and its account as one connection's. The link makes a new relay client for each connection, bound to that
    // connection's account and never reused, so the same relay read before and after the account means the account is its.
    internal static (T? Relay, string? Account) Connection<T>(Func<T?> relay, Func<string?> account) where T : class
    {
        while (true)
        {
            var before = relay();
            var id = account();
            if (ReferenceEquals(before, relay())) { return before is null ? (null, null) : (before, id); }
        }
    }

    // connection: the link's relay and account, read together; records: the account records bound to one relay.
    internal void Follow<T>(Func<FleetState> state, Func<(T? Relay, string? Account)> connection, Func<T?, IAccountRecords> records,
        Func<AccountKeyringIdentity?> identity, Action<Action> changed) where T : class
    {
        // One read of the link: the relay compared, the account taken and the records' relay are the same connection's, and
        // each connection's records stay bound to it, so a cycle still in flight after a switch never reaches the next account.
        void Update()
        {
            var (relay, account) = connection();
            Saw(state(), relay, account, () => (records(relay), identity()));
        }
        // Each change is read when it happens, so a sign-out queued behind a reconnect is still seen as one.
        changed(() =>
        {
            var (s, (relay, account)) = (state(), connection());
            post(() => Saw(s, relay, account, () => (records(relay), identity())));
        });
        post(Update);
    }

    object? now;
    bool signedOut;

    // One update from the link: relay is the connection, compared by reference. Signing out is
    // handled even when the link had already dropped to Connecting.
    internal void Saw(FleetState state, object? relay, string? account, Func<(IAccountRecords Records, AccountKeyringIdentity? Identity)> connect)
    {
        if (state == FleetState.Connected && relay is not null && account is not null)
        {
            signedOut = false;
            if (relay != now) { now = relay; var (records, identity) = connect(); Connected(records, identity, account); }
            return;
        }
        var was = now;
        now = null;
        if (state == FleetState.SignedOut) { if (!signedOut) { signedOut = true; SignedOut(); } }
        else if (was is not null) { Disconnected(); }
    }

    // Only raw ECDH is asked of the key, never its private half, so a key the TPM keeps serves too (#759 W6).
    internal static AccountKeyringIdentity IdentityOf(string deviceId, P256KeyPair key) => new(deviceId, key.Public, key.Dh);

    async Task Begin()
    {
        if (where is not { Account: { } account, Identity: { } identity, Records: var records }) { return; }
        // Only the account's own order roams under it: never one kept for another account, nor this device's own (#759 W7).
        Draw(order.UseAccount(account));
        var mine = ++run;
        // Each pass proves its own wrap afresh: one proved by an earlier connection or pass may not back what this one keeps.
        backed = null;
        starting = true;
        // Every relay and storage step checks it is still this start's: one turned off, signed out or switched meanwhile
        // publishes nothing and keeps no key (pwa/js/order-roam-wire.js #begin). The relay link follows the next account.
        var guarded = new Guarded(this, mine, account, records);
        var ring = new AccountKeyring(guarded, identity, account, guarded);
        AccountKeyringPull got;
        try { got = await ring.PullAsync(); }
        catch (Exception e) when (e is not OutOfMemoryException) { got = new(AccountKeyringState.Unavailable, null, "keyring"); }
        if (mine != run) { return; }
        starting = false;
        if (got is not { State: AccountKeyringState.Ready, Key: { } epochKey })
        {
            Report(got.State == AccountKeyringState.Waiting ? OrderRoamState.Waiting : OrderRoamState.Unavailable);
            return;
        }
        if (mine != run) { return; }
        Backed(ring, epochKey, account);
        if (floors?.Epoch != epochKey.Epoch) { floors = new(epochKey.Epoch); }
        var sealer = new OrderSealer(epochKey, account, identity.DeviceId, floors, time);
        sync = new(new CommitTransport(new OrderTransport(guarded), sealer), sealer, guarded, time);
        await (polling = Settle(sync.Pull(), mine));
    }

    // A holder's keyring pass while synced, so a device that joins later is wrapped to.
    async Task Serve(int mine)
    {
        if (serving || where is not { Account: { } account, Identity: { } identity, Records: var records }) { return; }
        serving = true;
        backed = null;
        try
        {
            var guarded = new Guarded(this, mine, account, records);
            var ring = new AccountKeyring(guarded, identity, account, guarded);
            if (await ring.PullAsync() is { State: AccountKeyringState.Ready, Key: { } key } && mine == run) { Backed(ring, key, account); }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { }
        finally { serving = false; }
    }

    // The account whose key this device's own wrap is known to back on the relay (account-key.md §4). Until a pass proves
    // that wrap opens to the current epoch's key, the kept key may be the only copy (a staged create, a self-wrap that
    // failed, or a stale or malformed wrap left in its place), so Stop keeps it. Only the last pass's proof counts: each pass clears it first.
    (string Account, string Epoch)? backed;
    Task? polling;

    void Backed(AccountKeyring ring, AccountEpochKey key, string account)
    {
        if (ring.SelfWrapped == key.Epoch) { backed = (account, key.Epoch); }
    }

    sealed class CommitTransport(IOrderTransport inner, OrderSealer sealer) : IOrderTransport
    {
        public Task<OrderGetResult> Get() => inner.Get();
        public async Task<OrderPutResult> Put(long version, byte[] body)
        {
            var r = await inner.Put(version, body);
            if (r.Status == OrderTransportStatus.Ok) { sealer.Committed(body); }
            return r;
        }
    }

    // One run's records, kept key and order store: once End() moves the run on, a reply still in
    // flight reads as a transport failure and nothing it carries reaches the relay, the key or the list.
    sealed class Guarded(OrderRoaming owner, int mine, string account, IAccountRecords records) : IAccountRecords, IKeyValueStore, IOrderStore
    {
        static readonly RecordResult Gone = new("transport", 0, null);
        readonly IOrderStore store = owner.order.SyncStore();
        bool Live => owner.run == mine;

        public async Task<RecordResult> GetAsync(string kind, string id)
        {
            if (!Live) { return Gone; }
            var r = await records.GetAsync(kind, id);
            return Live ? r : Gone;
        }

        public async Task<RecordResult> PutAsync(string kind, string id, long expectedVersion, byte[] body)
        {
            if (!Live) { return Gone; }
            var r = await records.PutAsync(kind, id, expectedVersion, body);
            return Live ? r : Gone;
        }

        // An ended start reads no kept key and gets none back; a null would read as "no key" and start a create.
        public async Task<byte[]?> GetAsync(string key)
        {
            if (!Live) { throw new InvalidOperationException("ended"); }
            var kept = await owner.kept.GetAsync(key);
            return Live ? kept : throw new InvalidOperationException("ended");
        }
        // A write still under way when the start ends is taken back unless a start for the same account runs again,
        // so turning off or signing out keeps no key; an ended start's write or delete fails as its read does.
        // Taking back a staged candidate's promotion restores the candidate instead: its manifest has landed and may
        // name this device the only holder, so the next start keeps it (#8200's P1).
        public async Task PutAsync(string key, byte[] value)
        {
            if (!Live) { throw new InvalidOperationException("ended"); }
            var before = await owner.kept.GetAsync(key);
            await owner.kept.PutAsync(key, value);
            if (Live) { return; }
            if (!(owner.last == account && (owner.starting || owner.sync is not null)))
            {
                if (before is { Length: 49 } staged && staged[48] == 1 && value.Length == 48 && staged.AsSpan(0, 48).SequenceEqual(value))
                {
                    await owner.kept.PutAsync(key, staged);
                }
                else { await owner.kept.DeleteAsync(key); }
            }
            throw new InvalidOperationException("ended");
        }
        public Task DeleteAsync(string key) => Live ? owner.kept.DeleteAsync(key) : throw new InvalidOperationException("ended");
        // Passes over the same kept store share one gate, whichever adapter reached it.
        public object Scope => owner.kept.Scope;

        public string Read() => store.Read();
        public bool Staged => store.Staged;
        public void Write(string text)
        {
            if (!Live) { throw new InvalidOperationException("ended"); }
            store.Write(text);
        }
        public void ApplyBatch(string text) => store.ApplyBatch(text);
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
        // Every settled cycle tells Settings, an unchanged state too: the status line's time moves on.
        Report(state, again: true);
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
        (starting, sync, polling) = (false, null, null);
        pushTimer?.Dispose();
        pushTimer = null;
    }


    async Task Stop()
    {
        floors = null;
        var proven = backed;
        backed = null;
        if (last is { } account && proven is { } p && p.Account == account)
        {
            var key = AccountKeyring.StoreKey(account);
            // A staged candidate's create may still land on the relay; the next start keeps or retries it.
            // A key the last pass's own wrap does not back may be the account's only copy: kept until one does.
            if (await kept.GetAsync(key) is not { Length: 48 } v || p.Epoch != Codec.Hex(v.AsSpan(0, 16))) { return; }
            await kept.DeleteAsync(key);
        }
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
