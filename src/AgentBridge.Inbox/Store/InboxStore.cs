using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Inbox.Contract;
using Microsoft.Data.Sqlite;
using static AgentBridge.Inbox.Contract.ReceiptState;

namespace AgentBridge.Inbox.Store;

// a2a store core (§3, §4); capacity enforcement (a2b) lives in InboxStore.Budget.cs. INERT: nothing references it yet. Narrowest readings, open until decided: one DB per account at
// <root>/<sha256(account)[..32 hex]>/inbox.db; schema user_version 6 (a version 1 store gains the keeper journal, a version 2 one the launch rows, a version 3 one the update-generation row, a version 4 one the sessions gate, a version 5 one the transport-owner lease, in place; the schedule ledger and the journal's hold column are added in place at 6), any other version refused (no migration policy yet); the AES-GCM
// body key belongs to one account store, wrapped with DPAPI CurrentUser in its meta row, and the public Open refuses off Windows (the
// DeliveryQueueStore pattern). Persisted strings are bounded in UTF-8 bytes. The complete envelope is kept: routing columns in the clear,
// every sender-set field as encrypted JSON (retained), the payload as an encrypted body (deleted at a terminal move). The caller passes an
// envelope it has already checked with Envelope.Validate; the store re-checks only what bounds its own rows (strings, envelope, payload size).
// The root is caller-supplied, one canonical path per host (the gate keys on its full path without a trailing separator; links/8.3 aliases are not resolved); the store-path-synced refusal (§4) is not implemented yet. Writers use BEGIN IMMEDIATE.
public sealed partial class InboxStore : IDisposable
{
    public const int MaxNameBytes = 256, MaxReasonBytes = 512, MaxEnvelopeBytes = 4096, MaxPayloadBytes = 256 * 1024;
    const int Sealing = 28;
    static readonly byte[] Entropy = "agent-bridge inbox body key v1"u8.ToArray();
    readonly object gate = new();
    readonly string root, path, account;
    readonly Func<DateTimeOffset> clock;
    readonly StoreLimits limits;
    readonly SqliteConnection db;
    readonly Mutex host;
    readonly Timer retry;
    SqliteTransaction? tx;
    byte[] key = [];
    bool disposed;

    InboxStore(string root, string path, string account, Func<DateTimeOffset> clock, StoreLimits limits)
    {
        (this.root, this.path, this.account, this.clock, this.limits) = (root, path, account, clock, limits);
        db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        (host, retry) = (new Mutex(false, HostMutexName(root)), new Timer(_ => Checkpoint()));
    }

    // Test-only fault injection; internal, visible only to AgentBridge.Inbox.Tests.
    internal Action<string>? Fault { get; set; }

    // Host alarm: settled tombstones stay charged to host metadata until GC, so say so once each time metadata crosses 3/4 of its cap.
    public Action<string>? Alarm { get; set; }
    int alarmed;

    public static InboxStore Open(string root, string account, Func<DateTimeOffset> clock, StoreLimits? limits = null) => OperatingSystem.IsWindows()
        ? Open(root, account, clock, Dpapi, limits) : throw new PlatformNotSupportedException("The inbox store requires DPAPI.");

    // Where an account's store lives under root, whether or not it exists yet.
    public static string FileOf(string root, string account) =>
        Path.Combine(Path.GetFullPath(root), Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(account)))[..32], "inbox.db");

    // Whether a folder under root has the shape FileOf gives an account's store. Any case counts, so a look-alike is still read as a
    // store; control folders beside the stores (the keeper's drain-locks) do not have it.
    public static bool IsStoreFolder(string name) => name.Length == 32 && name.All(char.IsAsciiHexDigit);

    // Test seam for the key wrap so the store logic also runs off Windows; internal, visible only to AgentBridge.Inbox.Tests.
    // §4: a new store's bootstrap DB, WAL and SHM growth is reserved under the host-wide gate before anything is created.
    internal static InboxStore Open(string root, string account, Func<DateTimeOffset> clock, Func<byte[], bool, byte[]> protect, StoreLimits? limits = null)
    {
        var file = FileOf(root, account);
        var dir = Path.GetDirectoryName(file)!;
        var store = new InboxStore(Path.GetFullPath(root), file, account, clock, limits ?? StoreLimits.Default);
        try
        {
            using (new HostGate(store.host)) { store.Bootstrap(); Directory.CreateDirectory(dir); store.db.Open(); store.Init(protect); }
            return store;
        }
        catch { store.Dispose(); throw; }
    }

    // #8585: the host sweep of a store other than the signed-in account's. A store left by a sign-out or an account switch still charges the
    // host-wide caps (Measure sums every store under root), so its settled rows are acknowledged and retention collects them here too. Only an
    // existing store is opened (by its folder, since the account is not known from it); nothing is admitted through it. (0, 0) when no store is there.
    public static (int Acked, int Collected) Maintain(string root, string folder, Func<DateTimeOffset> clock, StoreLimits? limits = null) => OperatingSystem.IsWindows()
        ? Maintain(root, folder, clock, Dpapi, limits) : throw new PlatformNotSupportedException("The inbox store requires DPAPI.");

    internal static (int Acked, int Collected) Maintain(string root, string folder, Func<DateTimeOffset> clock, Func<byte[], bool, byte[]> protect, StoreLimits? limits = null)
    {
        var file = Path.Combine(Path.GetFullPath(root), folder, "inbox.db");
        if (!IsStoreFolder(folder) || !File.Exists(file)) { return (0, 0); }
        using var store = new InboxStore(Path.GetFullPath(root), file, "", clock, limits ?? StoreLimits.Default);
        using (new HostGate(store.host)) { store.db.Open(); store.Init(protect); }
        return (store.AckAllSettled(), store.Collect());
    }

    void Init(Func<byte[], bool, byte[]> protect)
    {
        Exec("PRAGMA page_size=4096; PRAGMA auto_vacuum=INCREMENTAL; PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA max_page_count=32768;" +
            " PRAGMA journal_size_limit=16777216; PRAGMA wal_autocheckpoint=1000;");
        var version = Scalar<long>("PRAGMA user_version");
        var fresh = version == 0;
        if (fresh)
        {
            using var t = Begin();
            Exec("""
                CREATE TABLE meta(name TEXT PRIMARY KEY, value BLOB NOT NULL);
                CREATE TABLE operations(id BLOB PRIMARY KEY, fingerprint TEXT NOT NULL, session TEXT NOT NULL, stream BLOB NOT NULL, stream_epoch INTEGER NOT NULL,
                    seq INTEGER NOT NULL, verb INTEGER NOT NULL, accepted_at INTEGER NOT NULL, envelope BLOB NOT NULL, payload_bytes INTEGER NOT NULL,
                    meta_bytes INTEGER NOT NULL);
                CREATE INDEX operations_session ON operations(session);
                CREATE TABLE streams(stream BLOB PRIMARY KEY, kind INTEGER NOT NULL, host TEXT NOT NULL, session TEXT, epoch INTEGER NOT NULL);
                CREATE TABLE bodies(op BLOB PRIMARY KEY, data BLOB NOT NULL);
                CREATE TABLE receipts(op BLOB PRIMARY KEY, state INTEGER NOT NULL, reconciling INTEGER NOT NULL, reason TEXT, revision INTEGER NOT NULL, acked INTEGER NOT NULL DEFAULT 0);
                CREATE TABLE receipt_history(op BLOB NOT NULL, revision INTEGER NOT NULL, state INTEGER NOT NULL, reconciling INTEGER NOT NULL, reason TEXT, at INTEGER NOT NULL,
                    PRIMARY KEY(op, revision));
                CREATE TABLE outbox(cursor INTEGER PRIMARY KEY AUTOINCREMENT, op BLOB NOT NULL, revision INTEGER NOT NULL, state INTEGER NOT NULL);
                CREATE TABLE windows(stream BLOB NOT NULL, epoch INTEGER NOT NULL, mark INTEGER NOT NULL, PRIMARY KEY(stream, epoch));
                CREATE TABLE ahead(stream BLOB NOT NULL, epoch INTEGER NOT NULL, seq INTEGER NOT NULL, PRIMARY KEY(stream, epoch, seq));
                PRAGMA user_version=1;
                """);
            Commit();
            version = 1;
        }
        if (version == 1) { Migrate(fresh); version = 2; }
        if (version == 2)
        {
            // 3: the f2 launch-once rows (InboxStore.Launch.cs): the larger BootstrapDb must fit, and the one small transaction takes the
            // maintenance reservation like a migration batch.
            if (Measure().Db > limits.Db) { throw new StoreBackpressureException("backpressure: migration"); }
            MaintenanceGate(fresh);
            using var t = Begin();
            Exec("CREATE TABLE IF NOT EXISTS launches(request BLOB PRIMARY KEY, nonce BLOB NOT NULL, keeper TEXT, started INTEGER NOT NULL); PRAGMA user_version=3;");
            Commit();
            version = 3;
        }
        if (version == 3)
        {
            // 4: the f-u2 update-generation record (InboxStore.Update.cs), one row; gated like the step before.
            if (Measure().Db > limits.Db) { throw new StoreBackpressureException("backpressure: migration"); }
            MaintenanceGate(fresh);
            using var t = Begin();
            Exec("CREATE TABLE IF NOT EXISTS update_generation(id INTEGER PRIMARY KEY CHECK (id = 1), account TEXT NOT NULL, device TEXT NOT NULL," +
                " generation INTEGER NOT NULL, start INTEGER NOT NULL, deadline INTEGER NOT NULL, phase INTEGER NOT NULL); PRAGMA user_version=4;");
            Commit();
            version = 4;
        }
        if (version == 4)
        {
            // 5: the r-0 sessions gate (InboxStore.Sessions.cs), a row per inbox-owned session only; gated like the steps before.
            if (Measure().Db > limits.Db) { throw new StoreBackpressureException("backpressure: migration"); }
            MaintenanceGate(fresh);
            using var t = Begin();
            Exec("CREATE TABLE IF NOT EXISTS sessions(session TEXT PRIMARY KEY, owned INTEGER NOT NULL); PRAGMA user_version=5;");
            Commit();
            version = 5;
        }
        if (version == 5)
        {
            // 6: the f-u5 transport-owner lease (InboxStore.Lease.cs), one row; gated like the steps before.
            if (Measure().Db > limits.Db) { throw new StoreBackpressureException("backpressure: migration"); }
            MaintenanceGate(fresh);
            using var t = Begin();
            Exec("CREATE TABLE IF NOT EXISTS transport_lease(id INTEGER PRIMARY KEY CHECK (id = 1), owner TEXT NOT NULL, epoch INTEGER NOT NULL," +
                " state INTEGER NOT NULL, successor TEXT); CREATE TABLE IF NOT EXISTS ended(session TEXT PRIMARY KEY, at INTEGER NOT NULL) WITHOUT ROWID; PRAGMA user_version=6;");
            Commit();
        }
        else if (version != 6) { throw new InvalidDataException($"Inbox store schema {version} is not supported."); }
        // #8397: the journal's `hold` column (InboxStore.Keeper.cs), added in place with NO new user_version. Keepers of several releases
        // share this store and every release refuses any version but 6, so a bump would shut the older ones out. They name their columns, so
        // they neither read this one nor write it: a row of theirs has it NULL, which reads as before (unknown). Open holds the host gate,
        // so two processes never both add it; it is a small progress write (one schema row), so it waits for WAL headroom, never refuses.
        if (Scalar<long>("SELECT count(*) FROM pragma_table_info('keeper_submissions') WHERE name = 'hold'") == 0)
        {
            Progress(() => { using var t = Begin(); Exec("ALTER TABLE keeper_submissions ADD COLUMN hold INTEGER"); Commit(); return 0; });
        }
        // #8306: sessions whose ended launch row was pruned (InboxStore.Launch.cs), so Admit still fences them. A new store gets it in the
        // step to 6 (no extra WAL transaction); a store already at 6 gets it in place like `hold`.
        if (Scalar<long>("SELECT count(*) FROM sqlite_master WHERE name = 'ended'") == 0)
        {
            Progress(() => { using var t = Begin(); Exec("CREATE TABLE IF NOT EXISTS ended(session TEXT PRIMARY KEY, at INTEGER NOT NULL) WITHOUT ROWID"); Commit(); return 0; });
        }
        // #8288 N1b: the schedule ledger (InboxStore.Schedules.cs), a row per runtime schedule, created in place at version 6 like the
        // `hold` column above, for the same reason: no bump, so older keepers still open the store (they never name this table). One B-tree
        // (WITHOUT ROWID on the natural key), so BootstrapDb still covers the schema; a small progress write that waits for WAL headroom.
        if (Scalar<long>("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'keeper_schedules'") == 0)
        {
            Progress(() =>
            {
                using var t = Begin();
                Exec("CREATE TABLE IF NOT EXISTS keeper_schedules(session TEXT NOT NULL, epoch BLOB NOT NULL, runtime_id INTEGER NOT NULL, id BLOB NOT NULL," +
                    " prompt BLOB NOT NULL, interval_ms INTEGER, recurring INTEGER NOT NULL, created_at INTEGER NOT NULL, last_fired_at INTEGER," +
                    " PRIMARY KEY(session, epoch, runtime_id)) WITHOUT ROWID");
                Commit();
                return 0;
            });
        }
        Exec("INSERT OR IGNORE INTO meta VALUES('body-key', $0)", protect(RandomNumberGenerator.GetBytes(32), false));
        key = protect(Scalar<byte[]>("SELECT value FROM meta WHERE name = 'body-key'")!, true);
        // A new store's schema chain is durable once written: truncate its WAL so the bootstrap growth is returned before any admission.
        if (fresh) { Checkpoint(); }
    }

    // 2: the f1 keeper journal (InboxStore.Keeper.cs), added in place to a new or a version 1 store, whose rows take its charge and whose
    // claims, made with no journal, keep what they proved: uncertain stays submitting, admitted progress stays admitted (a missing row proves
    // no call only for claims made after this). Under the host gate Open holds: priced first, nothing written unless the repriced rows and
    // their grown reservations fit the host caps; then in batches of MigrationBatch operations, each its own transaction that starts only
    // with the maintenance WAL reservation free below the admission threshold (a busy checkpoint refuses). A refusal leaves version 1 with
    // every claim and body kept, and the open fails (backpressure: migration) until capacity frees; a crash between batches resumes, since
    // each batch takes only unrepriced rows and seeds just their journal rows, and version 2 is published by the last one.
    void Migrate(bool fresh)
    {
        var priced = Measure(MetaPerOp);
        if (priced.Metadata + priced.ReservedMetadata > limits.Metadata || priced.Db > limits.Db) { throw new StoreBackpressureException("backpressure: migration"); }
        const string Batch = "SELECT id FROM operations WHERE meta_bytes < $0 ORDER BY id LIMIT $5";
        while (true)
        {
            MaintenanceGate(fresh);
            using var t = Begin();
            Exec("CREATE TABLE IF NOT EXISTS keeper_submissions(op BLOB PRIMARY KEY, attempt INTEGER NOT NULL, state INTEGER NOT NULL, outcome INTEGER, native TEXT, reason TEXT);" +
                $" INSERT OR IGNORE INTO keeper_submissions(op, attempt, state, outcome) SELECT op, 1, 1 - reconciling, CASE WHEN reconciling = 0 THEN $1 END FROM receipts" +
                $" WHERE op IN ({Batch}) AND (reconciling = 1 OR state IN ($2, $3, $4));",
                MetaPerOp, (int)Contract.Outcome.Admitted, (int)ProviderAdmitted, (int)RuntimeIngested, (int)Applied, MigrationBatch);
            var repriced = Exec($"UPDATE operations SET meta_bytes = $0 WHERE id IN ({Batch})", MetaPerOp, null, null, null, null, MigrationBatch);
            if (repriced < MigrationBatch) { Exec("PRAGMA user_version=2"); }
            Commit();
            if (repriced < MigrationBatch) { return; }
        }
    }

    // A migration transaction starts only with the maintenance WAL reservation free below the admission threshold, after one checkpoint;
    // otherwise the open is refused with the store unchanged. A store created in this open has no rows: its schema growth is inside the
    // bootstrap WAL reserved before it was created.
    void MaintenanceGate(bool fresh)
    {
        if (!fresh && Measure().Wal + MaintenanceWal > limits.WalBackpressure && (!Checkpoint() || Measure().Wal + MaintenanceWal > limits.WalBackpressure))
        { throw new StoreBackpressureException("backpressure: migration"); }
    }

    // A send to a session the inbox does not own: refused, as HostInboxDelivery refuses one before it appends.
    public const string NotOwned = "inbox:not-owned";

    // §2 admission: dedup first, then bounds and the a1 sequence rules, then the §4 reservations (InboxStore.Budget.cs), in one transaction
    // under the host gate.
    public (Receipt? Receipt, string? Refused) Admit(Envelope env, bool owned = false)
    {
        var (f, id) = (env.Fields, env.Fields.OperationId);
        using (new HostGate(host))
        lock (gate)
        {
            using var t = Begin();
            if (Scalar<string>("SELECT fingerprint FROM operations WHERE id = $0", id) is { } fingerprint)
            { return (fingerprint == env.Fingerprint ? Outcome(id)!.Value.Receipt : new Receipt(IdentityConflict), null); }
            if (f.Account != account) { return (null, "account-mismatch"); }
            if (!Fits(f.Destination.LogicalSessionId, MaxNameBytes) || !Fits(env.Origin.Host, MaxNameBytes) || !Fits(env.Origin.Session, MaxNameBytes))
            { return (null, "field-too-long"); }
            var meta = JsonSerializer.SerializeToUtf8Bytes(new StoredEnvelope(f with { Payload = default }, env.Origin), StoreJson.Default.StoredEnvelope);
            if (meta.Length > MaxEnvelopeBytes) { return (null, "field-too-long"); }
            if (f.Payload.Length > MaxPayloadBytes) { return (null, "payload-too-large"); }
            if (f.Verb == Verb.CancelTurn && f.Payload.Length > 0) { return (null, "cancel-body"); }
            if (Sequence(env) is { } closed) { return (null, closed); }
            // #7791: an append that saw the session inbox-owned before its keeper's end committed is refused as a send to it now is (HostInboxDelivery),
            // never queued with no keeper to settle it. A retry of one admitted before the end found its receipt above. An owned admission
            // (a reply's append, InboxReplies) needs the session inbox-owned now, so it holds after the bounded ended memory evicts the session.
            if (OwnerOf(f.Destination.LogicalSessionId) != InputOwner.Inbox
                && (owned || Scalar<long>("SELECT count(*) FROM launches WHERE keeper = $0", $"{LaunchRow.EndedMark} {f.Destination.LogicalSessionId}") > 0
                    || Scalar<long>("SELECT count(*) FROM ended WHERE session = $0", f.Destination.LogicalSessionId) > 0))
            { return (null, NotOwned); }
            var body = f.Verb == Verb.CancelTurn ? [] : Crypt(id, f.Payload.Span, true, 0); // §4: a cancel is a metadata-only record
            if (Refusal(f, body.Length) is { } refused) { return (null, refused); }
            Exec("INSERT INTO operations VALUES($0, $1, $2, $3, $4, $5, $6, $7, $8, $9, $10)", id, env.Fingerprint, f.Destination.LogicalSessionId, f.StreamId,
                f.StreamEpoch, f.SenderSequence, (int)f.Verb, clock().UtcTicks, Crypt(id, meta, true, 1), body.Length, MetaPerOp);
            Exec("INSERT INTO bodies VALUES($0, $1)", id, body);
            Exec("INSERT INTO streams VALUES($0, $1, $2, $3, $4) ON CONFLICT DO UPDATE SET epoch = excluded.epoch", f.StreamId, (int)env.Origin.Kind,
                env.Origin.Host, env.Origin.Session, f.StreamEpoch);
            var mark = Watermark(f.StreamId, f.StreamEpoch);
            Exec("INSERT INTO ahead VALUES($0, $1, $2)", f.StreamId, f.StreamEpoch, f.SenderSequence);
            while (Exec("DELETE FROM ahead WHERE stream = $0 AND epoch = $1 AND seq = $2", f.StreamId, f.StreamEpoch, mark + 1) == 1) { mark++; }
            Exec("INSERT INTO windows VALUES($0, $1, $2) ON CONFLICT DO UPDATE SET mark = excluded.mark", f.StreamId, f.StreamEpoch, mark);
            var receipt = new Receipt(f.Verb == Verb.CancelTurn ? CancelRequested : Queued);
            Record(id, receipt, 1);
            Commit();
            return (receipt, null);
        }
    }

    static bool Fits(string? text, int bytes) => text is null || Encoding.UTF8.GetByteCount(text) <= bytes;

    // a1 ReferenceInbox.Sequence over durable rows: the first origin owns a stream; a lower epoch is stale; a new epoch needs the previous one
    // gap-free with no non-terminal work; a sequence at or under the watermark, or already accepted above it, is closed.
    string? Sequence(Envelope e)
    {
        var f = e.Fields;
        var owner = Rows("SELECT kind, host, session, epoch FROM streams WHERE stream = $0",
            r => (new Origin((OriginKind)r.GetInt32(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2)), r.GetInt64(3)), f.StreamId);
        if (owner is [var (origin, epoch)])
        {
            if (origin != e.Origin || epoch > f.StreamEpoch) { return "foreign-or-stale-stream"; }
            if (epoch < f.StreamEpoch && (Scalar<long>("SELECT count(*) FROM ahead WHERE stream = $0 AND epoch = $1", f.StreamId, epoch) > 0
                || Scalar<long>("SELECT count(*) FROM operations o JOIN receipts r ON r.op = o.id WHERE o.stream = $0 AND " + LiveRow(), f.StreamId) > 0))
            { return "stream-epoch-open"; }
        }
        return f.SenderSequence <= Watermark(f.StreamId, f.StreamEpoch) || Scalar<long>("SELECT count(*) FROM ahead WHERE stream = $0 AND epoch = $1 AND seq = $2",
            f.StreamId, f.StreamEpoch, f.SenderSequence) > 0 ? "sequence-closed" : null;
    }

    static readonly string Live = string.Join(", ", Enum.GetValues<ReceiptState>().Where(s => !new Receipt(s).IsTerminal).Select(s => (int)s));
    // A receipt still live (not final), as Receipt.IsTerminal: a settled steer stays provider-admitted, a settled turn (idle, turn or
    // runtime-gone) runtime-ingested, and a turn or runtime that ended before ingestion provider-admitted, but all are final.
    static string LiveRow(string r = "r.") => $"({r}state IN ({Live}) AND NOT ({r}state = {(int)ProviderAdmitted} AND {r}reconciling = 0" +
        $" AND IFNULL({r}reason, '') IN ('{Receipt.SteerSettled}', '{Receipt.SteerUnconfirmed}', '{Receipt.TurnSettled}', '{Receipt.RuntimeGone}'))" +
        $" AND NOT ({r}state = {(int)RuntimeIngested} AND {r}reconciling = 0 AND IFNULL({r}reason, '') IN ('{Receipt.IdleSettled}', '{Receipt.TurnSettled}', '{Receipt.RuntimeGone}')))";

    // §3 compare-and-set: the expected revision and the move's legality are checked against the persisted receipt inside the transaction,
    // so a stale writer can neither overwrite a newer (e.g. reconciling) receipt nor delete its body. Only a keeper's proof that every
    // attempt had no effect (provenNoEffect) lets a reconciling receipt take a no-effect outcome. §4: revisions are bounded so the metadata
    // reservation covers history growth, keeping the last one for a terminal move; a terminal move also releases the payload reservation.
    public string? Transition(Guid operationId, long expectedRevision, Receipt next, bool provenNoEffect = false)
    {
        if (!Fits(next.Reason, MaxReasonBytes)) { return "field-too-long"; }
        return Progress(() =>
        {
            using var t = Begin();
            if (Outcome(operationId) is not { } current) { return "unknown-operation"; }
            if (current.Revision != expectedRevision) { return "stale-revision"; }
            if (!Legal(provenNoEffect ? current.Receipt with { Reconciling = false } : current.Receipt, next)) { return "illegal-transition"; }
            if (current.Receipt is { State: Queued, Reconciling: false } && next is { State: Queued, Reconciling: true } && ClaimHeld(operationId)) { return LaunchRow.SuspendedCode; }
            if (expectedRevision >= MaxRevisions || expectedRevision + 1 == MaxRevisions && !next.IsTerminal) { return "revision-limit"; }
            Record(operationId, next, expectedRevision + 1);
            if (next.IsTerminal) { Exec($"DELETE FROM bodies WHERE op = $0; UPDATE operations SET payload_bytes = 0 WHERE id = $0; {RealMeta} WHERE id = $0", operationId); }
            Commit();
            return (string?)null;
        });
    }

    // A same-state update may change the reason or add reconciling, never clear it; otherwise only Receipt.Move or a cancel becoming unknown.
    static bool Legal(Receipt from, Receipt to)
    {
        if (from.IsTerminal) { return false; }
        if (to.State == from.State) { return to.Reconciling || !from.Reconciling; }
        if (from.State == CancelRequested && to.State == CancelUnknown) { return to.Reconciling; } // §3: cancel-unknown is always reconciling
        return !to.Reconciling && Moves(from, to.State);
    }

    static bool Moves(Receipt from, ReceiptState to)
    {
        try { from.Move(to); return true; } catch (InvalidOperationException) { return false; }
    }

    void Record(Guid id, Receipt receipt, long revision)
    {
        Exec("INSERT INTO receipts(op, state, reconciling, reason, revision) VALUES($0, $1, $2, $3, $4) ON CONFLICT DO UPDATE SET" +
            " state = excluded.state, reconciling = excluded.reconciling, reason = excluded.reason, revision = excluded.revision",
            id, (int)receipt.State, receipt.Reconciling, receipt.Reason, revision);
        Exec("INSERT INTO receipt_history VALUES($0, $1, $2, $3, $4, $5)", id, revision, (int)receipt.State, receipt.Reconciling, receipt.Reason, clock().UtcTicks);
        Fault?.Invoke("after-receipt");
        Exec("INSERT INTO outbox(op, revision, state) VALUES($0, $1, $2)", id, revision, (int)receipt.State);
    }

    // §4 AckOutcome: only the matching fingerprint and final revision of a terminal receipt; idempotent; never deletes evidence.
    public bool AckOutcome(Guid operationId, string fingerprint, long finalRevision) => Progress(() =>
    {
        if (Outcome(operationId) is not { Receipt.IsTerminal: true } o || o.Revision != finalRevision
            || Scalar<string>("SELECT fingerprint FROM operations WHERE id = $0", operationId) != fingerprint) { return false; }
        using var t = Begin();
        Exec("UPDATE receipts SET acked = 1 WHERE op = $0", operationId);
        Commit();
        return true;
    });

    // §4 for a sender whose custody is this store (the host's own answer route): its final results are already durable here, so each of a
    // session's settled operations of that verb is acknowledged at its own fingerprint and final revision, releasing its record slot. Evidence
    // stays until retention permits GC.
    public int AckSettled(string session, Verb verb)
    {
        List<(Guid Id, string Fingerprint, long Revision)> settled;
        lock (gate)
        {
            settled = Rows("SELECT o.id, o.fingerprint, r.revision FROM operations o JOIN receipts r ON r.op = o.id WHERE o.session = $0 AND o.verb = $1" +
                $" AND r.acked = 0 AND NOT {LiveRow()}", r => (r.GetGuid(0), r.GetString(1), r.GetInt64(2)), session, (int)verb);
        }
        return settled.Count(s => AckOutcome(s.Id, s.Fingerprint, s.Revision));
    }

    // §4 for a host whose every admitting sender is in its custody (the host routes deliver, answer and cancel on the sender's behalf and keep
    // each final result here): every settled operation, of any session and verb, is acknowledged at its own fingerprint and final revision, so
    // its session reserve is released and retention can collect it. Live operations are never touched.
    public int AckAllSettled()
    {
        List<(Guid Id, string Fingerprint, long Revision)> settled;
        lock (gate)
        {
            settled = Rows($"SELECT o.id, o.fingerprint, r.revision FROM operations o JOIN receipts r ON r.op = o.id WHERE r.acked = 0 AND NOT {LiveRow()}",
                r => (r.GetGuid(0), r.GetString(1), r.GetInt64(2)));
        }
        return settled.Count(s => AckOutcome(s.Id, s.Fingerprint, s.Revision));
    }

    // #8586, as ReferenceInbox.EndTarget: a proven end of the target settles its never-dispatched work (Queued or CancelRequested, not
    // reconciling) TargetEnded, so it no longer holds live metadata and its sender can acknowledge it. A null epoch is the logical session's
    // end and settles all of its work, successor-allowed included; an epoch settles only work addressed to that runtime. Dispatching work stays
    // reconciling until evidence settles it. A row the dispatcher claims meanwhile fails the revision check and is left to it. Returns the count.
    public int EndTarget(string session, Guid? runtimeEpoch, string reason)
    {
        List<(Guid Id, ReceiptState State, long Revision)> queued;
        lock (gate)
        {
            queued = Rows("SELECT o.id, r.state, r.revision FROM operations o JOIN receipts r ON r.op = o.id WHERE o.session = $0 AND r.reconciling = 0" +
                " AND r.state IN ($1, $2)", r => (r.GetGuid(0), (ReceiptState)r.GetInt32(1), r.GetInt64(2)), session, (int)Queued, (int)CancelRequested);
        }
        return queued.Count(q => (runtimeEpoch is null || Load(q.Id)?.Fields.Destination.RuntimeEpoch == runtimeEpoch)
            && Transition(q.Id, q.Revision, new Receipt(q.State).Move(TargetEnded, reason)) is null);
    }

    // #8600: a session's operations still Queued, in admission order, read off the plaintext columns only (no envelope or body is decrypted).
    public IReadOnlyList<(Guid Op, Verb Verb, string? Reason, DateTimeOffset AcceptedAt)> Waiting(string session)
    {
        lock (gate)
        {
            return Rows("SELECT o.id, o.verb, r.reason, o.accepted_at FROM operations o JOIN receipts r ON r.op = o.id WHERE o.session = $0 AND r.state = $1" +
                " ORDER BY o.rowid", r => (r.GetGuid(0), (Verb)r.GetInt32(1), r.IsDBNull(2) ? null : r.GetString(2), new DateTimeOffset(r.GetInt64(3), TimeSpan.Zero)),
                session, (int)Queued);
        }
    }

    public (Receipt Receipt, long Revision, bool Acked)? Outcome(Guid operationId) => Rows<(Receipt, long, bool)?>("SELECT state, reconciling, reason," +
        " revision, acked FROM receipts WHERE op = $0", r => (new((ReceiptState)r.GetInt32(0), r.GetBoolean(1), r.IsDBNull(2) ? null : r.GetString(2)),
        r.GetInt64(3), r.GetBoolean(4)), operationId).SingleOrDefault();

    // The complete immutable envelope as admitted, while its body is retained; it must reproduce the stored fingerprint.
    public Envelope? Load(Guid operationId)
    {
        lock (gate)
        {
            if (Rows("SELECT o.envelope, o.fingerprint, o.accepted_at, b.data FROM operations o JOIN bodies b ON b.op = o.id WHERE o.id = $0",
                r => ((byte[])r[0], r.GetString(1), r.GetInt64(2), (byte[])r[3]), operationId) is not [var (meta, fingerprint, accepted, body)]) { return null; }
            var stored = JsonSerializer.Deserialize(Crypt(operationId, meta, false, 1), StoreJson.Default.StoredEnvelope)!;
            var env = Envelope.Create(stored.Fields with { Payload = body.Length == 0 ? default : Crypt(operationId, body, false, 0) }, stored.Origin);
            return env.Fingerprint == fingerprint ? env with { AcceptedAt = new DateTimeOffset(accepted, TimeSpan.Zero) } : throw new InvalidDataException("stored envelope mismatch");
        }
    }

    public long Watermark(Guid stream, long epoch) { lock (gate) { return Scalar<long?>("SELECT mark FROM windows WHERE stream = $0 AND epoch = $1", stream, epoch) ?? 0; } }

    // What the sender set for a known operation (its payload by digest only), kept after a terminal settle drops the body: enough to
    // recognize a retry of it without disclosing anything.
    public (EnvelopeFields Fields, Origin Origin)? Sent(Guid operationId)
    {
        lock (gate)
        {
            if (Rows("SELECT envelope FROM operations WHERE id = $0", r => (byte[])r[0], operationId) is not [var meta]) { return null; }
            var stored = JsonSerializer.Deserialize(Crypt(operationId, meta, false, 1), StoreJson.Default.StoredEnvelope)!;
            return (stored.Fields with { Payload = default }, stored.Origin);
        }
    }

    // Sent and its receipt in one read, so a sweep or clear-ended between two reads cannot leave one without the other (#8174 review).
    public (EnvelopeFields Fields, Origin Origin, Receipt Receipt)? SentOutcome(Guid operationId)
    {
        lock (gate)
        {
            if (Rows("SELECT o.envelope, r.state, r.reconciling, r.reason FROM operations o JOIN receipts r ON r.op = o.id WHERE o.id = $0",
                r => ((byte[])r[0], new Receipt((ReceiptState)r.GetInt32(1), r.GetBoolean(2), r.IsDBNull(3) ? null : r.GetString(3))), operationId)
                is not [var (meta, receipt)]) { return null; }
            var stored = JsonSerializer.Deserialize(Crypt(operationId, meta, false, 1), StoreJson.Default.StoredEnvelope)!;
            return (stored.Fields with { Payload = default }, stored.Origin, receipt);
        }
    }

    public IReadOnlyList<(long Cursor, Guid Op, long Revision, ReceiptState State)> Outbox(long after) =>
        Rows("SELECT cursor, op, revision, state FROM outbox WHERE cursor > $0 ORDER BY cursor", r => (r.GetInt64(0), r.GetGuid(1), r.GetInt64(2), (ReceiptState)r.GetInt32(3)), after);

    public IReadOnlyList<ReceiptState> History(Guid operationId) =>
        Rows("SELECT state FROM receipt_history WHERE op = $0 ORDER BY revision", r => (ReceiptState)r.GetInt32(0), operationId);

    // AES-GCM: nonce | tag | ciphertext, a fresh nonce per row; the operation ID and purpose (0 payload, 1 envelope) as associated data.
    byte[] Crypt(Guid id, ReadOnlySpan<byte> input, bool seal, byte purpose)
    {
        var (output, aad) = (new byte[seal ? Sealing + input.Length : input.Length - Sealing], (byte[])[.. id.ToByteArray(), purpose]);
        using var gcm = new AesGcm(key, 16);
        if (seal) { RandomNumberGenerator.Fill(output.AsSpan(0, 12)); gcm.Encrypt(output.AsSpan(0, 12), input, output.AsSpan(Sealing), output.AsSpan(12, 16), aad); }
        else { gcm.Decrypt(input[..12], input[Sealing..], input[12..Sealing], output, aad); }
        return output;
    }

    [SupportedOSPlatform("windows")]
    static byte[] Dpapi(byte[] bytes, bool unprotect) => unprotect
        ? ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.CurrentUser) : ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);

    sealed class Scope(InboxStore store) : IDisposable { public void Dispose() { store.tx?.Dispose(); store.tx = null; } }

    Scope Begin() { tx = db.BeginTransaction(deferred: false); return new(this); } // BEGIN IMMEDIATE: every writer reads, then writes

    internal object? Pragma(string name) { lock (gate) { using var c = Cmd("PRAGMA " + name); return c.ExecuteScalar(); } }

    void Commit()
    {
        tx!.Commit();
        tx.Dispose();
        tx = null;
        AfterCommit();
    }

    SqliteCommand Cmd(string sql, params object?[] args)
    {
        var c = db.CreateCommand();
        (c.CommandText, c.Transaction) = (sql, tx);
        for (var i = 0; i < args.Length; i++) { c.Parameters.AddWithValue("$" + i, args[i] ?? DBNull.Value); }
        return c;
    }

    int Exec(string sql, params object?[] args) { using var c = Cmd(sql, args); return c.ExecuteNonQuery(); }

    T? Scalar<T>(string sql, params object?[] args) { using var c = Cmd(sql, args); return c.ExecuteScalar() is { } v and not DBNull ? (T)v : default; }

    List<T> Rows<T>(string sql, Func<SqliteDataReader, T> read, params object?[] args)
    {
        lock (gate)
        {
            using var c = Cmd(sql, args);
            using var r = c.ExecuteReader();
            var rows = new List<T>();
            while (r.Read()) { rows.Add(read(r)); }
            return rows;
        }
    }

    public void Dispose()
    {
        lock (gate) { disposed = true; tx?.Dispose(); db.Dispose(); }
        retry.Dispose();
        host.Dispose();
    }
}

internal sealed record StoredEnvelope(EnvelopeFields Fields, Origin Origin);

[JsonSerializable(typeof(StoredEnvelope))]
internal sealed partial class StoreJson : JsonSerializerContext;
