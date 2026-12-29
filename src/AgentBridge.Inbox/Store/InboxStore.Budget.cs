using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Contract;
using Microsoft.Data.Sqlite;

namespace AgentBridge.Inbox.Store;

// §4 caps in bytes, aggregate across every account store under one profile root. Defaults are the contract's; a fixture may lower them.
public sealed record StoreLimits(long Payload, long Metadata, long Db, long Wal, long WalBackpressure, long CheckpointAbove, long Shm, long SessionBytes, int SessionOps)
{
    public static readonly StoreLimits Default = new(64L << 20, 48L << 20, 128L << 20, 16L << 20, 8L << 20, 4L << 20, 1L << 20, 2L << 20, 128);
}

// Db is charged DB bytes: per store, max(physical, max(used pages, worst-case model) + reservations) (see InboxStore.Charge).
public sealed record StoreUsage(long Db, long Wal, long Shm, long Payload, long Metadata, long ReservedPayload, long ReservedMetadata);

public sealed class StoreBackpressureException(string reason) : IOException(reason);

// a2b capacity (§4). Every writer takes the host-wide named mutex (per profile root, across processes) and then the store lock, and
// holds both through measurement, reservation and commit; usage is always remeasured from disk and durable rows, so an abandoned mutex
// needs no ledger repair. Admission refuses with named backpressure and never evicts; progress writers (transitions, acks) wait for WAL
// headroom, retrying the checkpoint on a timer. Readings: each session with unacknowledged work holds its protected answer/cancel/gap
// reserve against the host payload, metadata and DB caps and its own 2 MiB, which counts only live and unacknowledged operations: an acked
// (settled) record leaves the session's bytes and slots but stays charged to host metadata and DB, and a progress record to the metadata
// reserve, as its retained tombstone, until GC (beyond the reserve it draws general bytes). DB usage is the logical
// size, WAL-resident pages included. WAL completion headroom is the gap between the 8 MiB admission threshold and the 16 MiB cap.
// Deferred: GC and 24 h retention, CloseGap use of the gap reserve, principal quotas, store-path-synced.
public sealed partial class InboxStore
{
    internal const int MaxRevisions = 12;
    const long Cell = 64, Int = 9, Id = 16, MaxBody = 256 << 10;
    // Worst-case encoded bytes per operation: the row (with its encrypted envelope) and its id/session indexes, the body's index entry, ahead
    // and window rows with their indexes, a stream row with its index, the receipt row, the keeper journal row with its index, and per revision a
    // history row with its index plus an outbox row. Strings and the envelope at their admission bounds.
    const long OpRows = (2 * Id + 64 + MaxNameBytes + MaxEnvelopeBytes + Sealing + 7 * Int + Cell) + (Id + Int + Cell) + (MaxNameBytes + Int + Cell)
        + (Id + Int + 2 * Cell) + 4 * (Id + 2 * Int + Cell) + (Id + 2 * MaxNameBytes + 2 * Int + 2 * Cell) + (Id + MaxReasonBytes + 4 * Int + Cell) + (Id + Int + Cell)
        + (2 * Id + 2 * MaxReasonBytes + 3 * Int + 2 * Cell);
    const long RevisionRows = (Id + 4 * Int + MaxReasonBytes + Cell) + (Id + 2 * Int + Cell) + (Id + 4 * Int + Cell);
    internal const long MetaPerOp = OpRows + MaxRevisions * RevisionRows;
    // #8568: a settled operation's receipt and history are final, so its charge drops from MetaPerOp to the same row model at the strings'
    // real sizes (session, envelope, stream origin, receipt and history reasons) and its real revision count. The keeper row keeps its bound,
    // since a keeper may still finish its journal row after the receipt settles. min() keeps the charge from ever growing.
    const long RealFixed = OpRows - 4 * MaxNameBytes - MaxEnvelopeBytes - Sealing - MaxReasonBytes, RevisionFixed = RevisionRows - MaxReasonBytes;
    static readonly string RealSize = $"""
        ({RealFixed} + 2 * length(CAST(operations.session AS BLOB)) + length(operations.envelope)
            + coalesce((SELECT length(CAST(s.host AS BLOB)) + coalesce(length(CAST(s.session AS BLOB)), 0) FROM streams s WHERE s.stream = operations.stream), {2 * MaxNameBytes})
            + coalesce((SELECT length(CAST(r.reason AS BLOB)) FROM receipts r WHERE r.op = operations.id), 0)
            + (SELECT count(*) * {RevisionFixed} + coalesce(sum(length(CAST(h.reason AS BLOB))), 0) FROM receipt_history h WHERE h.op = operations.id))
        """;
    static readonly string RealMeta = $"UPDATE operations SET meta_bytes = min(meta_bytes, {RealSize})";
    const int Answers = 2, Cancels = 2, Gaps = 4;
    const long ReservePayload = Answers * (MaxBody + Sealing);
    internal const long ReserveMetadata = (Answers + Cancels + Gaps) * MetaPerOp;
    // WAL frames are 4120 bytes; a worst-case admission measured 84 (65 body overflow pages, envelope overflow, index/table pages and
    // splits), so 448 KiB (111 frames) keeps margin; a worst-case transition or ack stays well under 64 KiB. Both are pinned by a test.
    internal const long AdmissionWal = 448 << 10, ProgressWal = 64 << 10;
    // EndSession settles all of a session's open operations in one transaction, so it reserves per open operation: a full contiguous
    // session measured 40 frames (165 KB); 77 open operations scattered among maximum-envelope rows measured 223 frames (~11 KB each,
    // every one on pages of its own). Both are pinned by tests (#8306).
    internal const long EndWal = 128 << 10, EndWalPerOp = 16 << 10;
    internal static long EndWalFor(long open) => EndWal + open * EndWalPerOp;
    // §4 maintenance reservation, per migration transaction: MigrationBatch rewritten operations rows (leaf, overflow, free-list and
    // pointer-map pages) plus their keeper rows stay inside it; a worst-case batch (largest envelopes) measured 79 frames (325 KB), pinned
    // by a test.
    internal const long MaintenanceWal = 2 << 20;
    internal const int MigrationBatch = 64;
    // §4 keeper/launch/status row reservation: one launch row with its index.
    internal const long LaunchWal = 16 << 10;
    // DB charge per store is max(physical, max(used pages, model) + reservations), so a page split inside the model charges nothing. The
    // model is BootstrapDb plus, per operation, its paged body, MetaPerOp and an envelope-overflow page, and Future (twice a revision's row
    // bytes) per written revision: rows in B-tree pages that stay at least half full. BootstrapDb covers what that misses: 29 B-trees (27
    // schema objects, sqlite_schema, sqlite_sequence) each with up to 4 levels of one partly filled page, and the auto_vacuum pointer-map
    // pages (one per 819, at most 41 under max_page_count), plus MaxLaunches launch rows (request, nonce, keeper identity, time) in half-full pages, the one update-generation row, MaxOwnedSessions sessions rows with their index entries (each name stored twice), the one transport-lease row, and MaxLaunches pruned-ended session names in one WITHOUT ROWID table (#8306): 227 of 230 pages (keeper_schedules rows are charged physically when written). A live receipt reserves Future per unwritten revision, so a
    // transition only moves bytes from reservation to model; transitions never refuse. Each session's DB reserve covers its protected
    // answers' paged bodies and every protected answer's and cancel's rows and revisions (OpDb); a retained row keeps its share, acked or
    // not, until GC, and only a body (freed at settle) returns early.
    const long Page = 4096, Future = 2 * RevisionRows, OpModel = MetaPerOp + Page, OpDb = Page + MaxRevisions * Future;
    const long ReserveDb = Answers * ((MaxBody + Sealing + Page - 5) / (Page - 4) * Page) + (Answers + Cancels) * OpDb;
    // Free pages hold no model bytes, so they only cap the charge from below (physical size); reservations stack on the model.
    static long Charge(long used, long model, long free, long reserved) => Math.Max(used + free, Math.Max(used, model) + reserved);
    static long Paged(long bytes) => (bytes + Page - 5) / (Page - 4) * Page;
    internal const long BootstrapDb = 920 << 10, BootstrapWal = 256 << 10, ShmPerStore = 32 << 10;
    static string Reserved => $"""
        SELECT (SELECT coalesce(sum(payload_bytes), 0) FROM operations), (SELECT coalesce(sum(max(meta_bytes, $8)), 0) FROM operations),
            coalesce(sum(max(0, $0 - p)), 0), coalesce(sum(max(0, $1 - m)), 0),
            (SELECT page_count * page_size FROM pragma_page_count(), pragma_page_size()),
            (SELECT freelist_count * page_size FROM pragma_freelist_count(), pragma_page_size()), coalesce(sum(max(0, $2 - d)), 0),
            (SELECT coalesce(sum(($4 - revision) * $5), 0) FROM receipts WHERE {LiveRow("")}),
            $6 + (SELECT coalesce(sum((o.payload_bytes + 4091) / 4092 * 4096 + $7 + r.revision * $5), 0) FROM operations o JOIN receipts r ON r.op = o.id)
            FROM (SELECT
            sum(CASE WHEN o.verb = 3 AND r.acked = 0 THEN o.payload_bytes ELSE 0 END) p, sum(CASE WHEN o.verb IN (2, 3) THEN max(o.meta_bytes, $8) ELSE 0 END) m,
            sum(CASE WHEN o.verb IN (2, 3) THEN (o.payload_bytes + 4091) / 4092 * 4096 + $3 ELSE 0 END) d
            FROM operations o JOIN receipts r ON r.op = o.id GROUP BY o.session HAVING sum(r.acked = 0) > 0)
        """;

    internal int WalWaits, CheckpointBusy;
    internal long PeakWal;
    (long Used, long Model, long Free, long Reserved) own; // this store's share of the last Measure

    internal static string HostMutexName(string root) => MutexName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)));
    static string MutexName(string root) => @"Global\AgentBridge.Inbox." + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root)))[..32];

    sealed class HostGate : IDisposable
    {
        readonly Mutex mutex;
        public HostGate(Mutex mutex)
        {
            this.mutex = mutex;
            try { mutex.WaitOne(); } catch (AbandonedMutexException) { } // now owned; usage is remeasured from disk anyway
        }
        public void Dispose() => mutex.ReleaseMutex();
    }

    public StoreUsage Usage() { lock (gate) { return Measure(); } }

    // metaFloor prices every operation's metadata at no less than it, so a migration that reprices rows can be checked before it writes.
    StoreUsage Measure(long metaFloor = 0)
    {
        var u = new StoreUsage(0, 0, 0, 0, 0, 0, 0);
        foreach (var file in Directory.Exists(root) ? Directory.EnumerateDirectories(root).Select(d => Path.Combine(d, "inbox.db")).Where(File.Exists) : [])
        {
            var (size, wal, shm) = (Size(file), Size(file + "-wal"), Size(file + "-shm"));
            using var other = file == path && db.State == System.Data.ConnectionState.Open ? null
                : new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
            other?.Open();
            using var c = (other ?? db).CreateCommand();
            (c.CommandText, c.Transaction) = (Reserved, other is null ? tx : null);
            c.Parameters.AddWithValue("$0", ReservePayload);
            c.Parameters.AddWithValue("$1", ReserveMetadata);
            c.Parameters.AddWithValue("$2", ReserveDb);
            c.Parameters.AddWithValue("$3", OpDb);
            c.Parameters.AddWithValue("$4", MaxRevisions);
            c.Parameters.AddWithValue("$5", Future);
            c.Parameters.AddWithValue("$6", BootstrapDb);
            c.Parameters.AddWithValue("$7", OpModel);
            c.Parameters.AddWithValue("$8", metaFloor);
            using var r = c.ExecuteReader();
            r.Read();
            // Free pages are reusable by this store only: they absorb its own reservations, never another store's.
            var physical = Math.Max(size, r.GetInt64(4));
            var store = (Used: physical - r.GetInt64(5), Model: r.GetInt64(8), Free: r.GetInt64(5), Reserved: r.GetInt64(6) + r.GetInt64(3) + r.GetInt64(7));
            if (other is null) { own = store; }
            u = new(u.Db + Charge(store.Used, store.Model, store.Free, store.Reserved), u.Wal + wal, u.Shm + shm,
                u.Payload + r.GetInt64(0), u.Metadata + r.GetInt64(1), u.ReservedPayload + r.GetInt64(2), u.ReservedMetadata + r.GetInt64(3));
        }
        return u;
    }

    static long Size(string file) => File.Exists(file) ? new FileInfo(file).Length : 0;

    // §4: a new store charges its bootstrap DB/WAL growth, and any open charges its SHM, before anything is created.
    void Bootstrap()
    {
        var (u, fresh) = (Measure(), !File.Exists(path));
        var refused = fresh && u.Db + BootstrapDb > limits.Db ? "backpressure: db"
            : fresh && u.Wal + BootstrapWal > limits.WalBackpressure ? "backpressure: wal"
            : !File.Exists(path + "-shm") && u.Shm + ShmPerStore > limits.Shm ? "backpressure: shm" : null;
        if (refused is not null) { throw new StoreBackpressureException(refused); }
    }

    // Admission: the reservation after acceptance must fit every host component and the session, including the protected reserve the session
    // will hold. Progress work (answers, metadata-only cancels) draws on that reserve within its own slots; ordinary work never does.
    string? Refusal(EnvelopeFields f, long payload)
    {
        var u = Measure();
        if (u.Wal + AdmissionWal > limits.WalBackpressure) { retry.Change(0, Timeout.Infinite); return "backpressure: wal"; }
        var (answer, progress) = (f.Verb == Verb.Answer, f.Verb is Verb.Answer or Verb.CancelTurn);
        // A settled ordinary row is a tombstone: it stays charged to the host (Measure) until GC, but not to its session's quota, or a
        // session no one acks for wedges for good after its lifetime's worth of mail (78 at the worst-case row charge). An acked row leaves it too.
        var (ordinary, sameVerb, bytes, answerPayload, progressMeta, live, paged, liveProgressMeta) = Rows($"SELECT coalesce(sum(r.acked = 0 AND o.verb NOT IN (2, 3) AND {LiveRow()}), 0)," +
            " coalesce(sum(r.acked = 0 AND o.verb = $1), 0), coalesce(sum(CASE WHEN r.acked = 0 AND (o.verb IN (2, 3) OR " + LiveRow() + ") THEN o.payload_bytes + o.meta_bytes END), 0), coalesce(sum(CASE WHEN r.acked = 0 AND o.verb = 3 THEN o.payload_bytes END), 0)," +
            " coalesce(sum(CASE WHEN o.verb IN (2, 3) THEN o.meta_bytes END), 0), coalesce(sum(r.acked = 0), 0), coalesce(sum(CASE WHEN o.verb IN (2, 3)" +
            " THEN (o.payload_bytes + 4091) / 4092 * 4096 + $2 END), 0), coalesce(sum(CASE WHEN r.acked = 0 AND o.verb IN (2, 3) THEN o.meta_bytes END), 0) FROM operations o JOIN receipts r" +
            " ON r.op = o.id WHERE o.session = $0", r => (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5),
            r.GetInt64(6), r.GetInt64(7)), f.Destination.LogicalSessionId, (int)f.Verb, OpDb)[0];
        var (beforeP, beforeM) = live == 0 ? (0L, 0L) : (Math.Max(0, ReservePayload - answerPayload), Math.Max(0, ReserveMetadata - progressMeta));
        var (afterP, afterM) = (Math.Max(0, ReservePayload - answerPayload - (answer ? payload : 0)), Math.Max(0, ReserveMetadata - progressMeta - (progress ? MetaPerOp : 0)));
        var (beforeD, afterD) = (live == 0 ? 0 : Math.Max(0, ReserveDb - paged), Math.Max(0, ReserveDb - paged - (progress ? Paged(payload) + OpDb : 0)));
        var reserve = (MaxRevisions - 1) * Future + afterD - beforeD + afterM - beforeM;
        // The session's own 2 MiB holds only unacknowledged work, so only unacknowledged progress draws down its protected metadata credit;
        // the host deltas keep retained progress, as the host reservation does.
        var (needP, needM) = (u.Payload + payload + u.ReservedPayload + afterP - beforeP, u.Metadata + MetaPerOp + u.ReservedMetadata + afterM - beforeM);
        var high = needM > limits.Metadata / 4 * 3;
        if (Interlocked.Exchange(ref alarmed, high ? 1 : 0) == 0 && high)
        {
            Alarm?.Invoke($"Inbox metadata is at {needM * 100 / limits.Metadata}% of its cap: settled mail stays charged until GC, and new mail backpressures at the cap");
        }
        return needP > limits.Payload ? "backpressure: payload" : needM > limits.Metadata ? "backpressure: metadata"
            : u.Db - Charge(own.Used, own.Model, own.Free, own.Reserved) + Charge(own.Used, own.Model + Paged(payload) + OpModel + Future, own.Free,
                own.Reserved + reserve) > limits.Db ? "backpressure: db"
            : progress && sameVerb >= (answer ? Answers : Cancels) ? "backpressure: protected"
            : !progress && ordinary >= limits.SessionOps - Answers - Cancels - Gaps ? "backpressure: session"
            : bytes + payload + MetaPerOp + (progress ? 0 : afterP + Math.Max(0, ReserveMetadata - liveProgressMeta)) > limits.SessionBytes ? "backpressure: session" : null;
    }

    // §4 headroom for new sessions' first appends, one per prompt size: the host-component checks Refusal makes for a session with no live
    // mail (payload, metadata, and the DB model and reserve it would start to hold), summed over every prompt, so prompts held together but
    // not yet appended cannot each claim the same room. Null when all would be admitted on those components; otherwise the refusal.
    public string? Headroom(params long[] promptBytes)
    {
        var (payload, meta, model, reserve) = (0L, 0L, 0L, 0L);
        foreach (var bytes in promptBytes)
        {
            payload += bytes + Sealing + ReservePayload;
            meta += MetaPerOp + ReserveMetadata;
            model += Paged(bytes + Sealing) + OpModel + Future;
            reserve += (MaxRevisions - 1) * Future + ReserveDb + ReserveMetadata;
        }
        lock (gate)
        {
            var u = Measure();
            return u.Wal + AdmissionWal > limits.WalBackpressure ? "backpressure: wal"
                : u.Payload + payload + u.ReservedPayload > limits.Payload ? "backpressure: payload"
                : u.Metadata + meta + u.ReservedMetadata > limits.Metadata ? "backpressure: metadata"
                : u.Db - Charge(own.Used, own.Model, own.Free, own.Reserved) + Charge(own.Used, own.Model + model, own.Free, own.Reserved + reserve) > limits.Db
                    ? "backpressure: db" : null;
        }
    }
    internal long ProgressWaitMs = 30_000;
    // Transitions and acks: wait, without writing, until the WAL plus this writer's worst case fits the cap; the checkpoint is retried each round.
    T Progress<T>(Func<T> write) => Progress(write, ProgressWal);

    T Progress<T>(Func<T> write, long wal) => Progress(write, () => wal);

    // The reservation is computed under the gate, so it sizes the write that follows.
    T Progress<T>(Func<T> write, Func<long> wal)
    {
        var deadline = Environment.TickCount64 + ProgressWaitMs;
        while (true)
        {
            using (new HostGate(host))
            lock (gate)
            {
                if (Measure().Wal + wal() <= limits.Wal) { return write(); }
                WalWaits++;
            }
            // Measure is host-wide but Checkpoint truncates only this store, so a successful checkpoint is no progress (#9483).
            if (Environment.TickCount64 > deadline) { throw new StoreBackpressureException("backpressure: wal-wait"); }
            Checkpoint();
            Thread.Sleep(20);
        }
    }

    void AfterCommit()
    {
        var wal = Size(path + "-wal");
        PeakWal = Math.Max(PeakWal, wal);
        if (wal > limits.CheckpointAbove) { Checkpoint(); }
    }

    // A busy checkpoint is never ignored: it re-arms an independent timer that retries until the WAL is truncated.
    internal bool Checkpoint()
    {
        lock (gate)
        {
            if (disposed) { return true; }
            var busy = Rows("PRAGMA wal_checkpoint(TRUNCATE)", r => r.GetInt64(0))[0] != 0;
            if (busy) { CheckpointBusy++; retry.Change(50, Timeout.Infinite); }
            return !busy;
        }
    }
}
