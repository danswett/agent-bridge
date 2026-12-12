using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Contract;
using Microsoft.Data.Sqlite;
using static AgentBridge.Inbox.Contract.ReceiptState;

namespace AgentBridge.Inbox.Store;

// a2a store core (§3, §4). INERT: nothing references it yet, and admission has NO capacity enforcement (no budget, WAL gate, session
// ceiling or protected progress) until cut a2b. Narrowest readings, open until decided: one DB per account at
// <root>/<sha256(account)[..32 hex]>/inbox.db; schema user_version 1, any other version refused (no migration policy yet); the AES-GCM
// body key belongs to one account store, wrapped with DPAPI CurrentUser in its meta row, and the public Open refuses off Windows (the
// DeliveryQueueStore pattern). Persisted strings are bounded in UTF-8 bytes. Only routing, dedup and sequence metadata are persisted.
public sealed class InboxStore : IDisposable
{
    public const int MaxNameBytes = 256, MaxReasonBytes = 512;
    const int Sealing = 28;
    static readonly byte[] Entropy = "agent-bridge inbox body key v1"u8.ToArray();
    readonly object gate = new();
    readonly string account;
    readonly Func<DateTimeOffset> clock;
    readonly SqliteConnection db;
    SqliteTransaction? tx;
    byte[] key = [];

    InboxStore(string account, Func<DateTimeOffset> clock, SqliteConnection db) => (this.account, this.clock, this.db) = (account, clock, db);

    // Test-only fault injection; internal, visible only to AgentBridge.Inbox.Tests.
    internal Action<string>? Fault { get; set; }

    public static InboxStore Open(string root, string account, Func<DateTimeOffset> clock) => OperatingSystem.IsWindows()
        ? Open(root, account, clock, Dpapi) : throw new PlatformNotSupportedException("The inbox store requires DPAPI.");

    // Test seam for the key wrap so the store logic also runs off Windows; internal, visible only to AgentBridge.Inbox.Tests.
    internal static InboxStore Open(string root, string account, Func<DateTimeOffset> clock, Func<byte[], bool, byte[]> protect)
    {
        var dir = Path.Combine(Path.GetFullPath(root), Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(account)))[..32]);
        var path = Path.Combine(Directory.CreateDirectory(dir).FullName, "inbox.db");
        var store = new InboxStore(account, clock, new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()));
        try { store.db.Open(); store.Init(protect); return store; } catch { store.Dispose(); throw; }
    }

    void Init(Func<byte[], bool, byte[]> protect)
    {
        Exec("PRAGMA page_size=4096; PRAGMA auto_vacuum=INCREMENTAL; PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA max_page_count=32768;" +
            " PRAGMA journal_size_limit=16777216; PRAGMA wal_autocheckpoint=1000;");
        var version = Scalar<long>("PRAGMA user_version");
        if (version == 0)
        {
            using var t = Begin();
            Exec("""
                CREATE TABLE meta(name TEXT PRIMARY KEY, value BLOB NOT NULL);
                CREATE TABLE operations(id BLOB PRIMARY KEY, fingerprint TEXT NOT NULL, origin_kind INTEGER NOT NULL, origin_host TEXT NOT NULL, origin_session TEXT,
                    session TEXT NOT NULL, runtime_epoch BLOB, stream BLOB NOT NULL, stream_epoch INTEGER NOT NULL, seq INTEGER NOT NULL, verb INTEGER NOT NULL,
                    class INTEGER NOT NULL, created_at INTEGER NOT NULL, expires_at INTEGER, accepted_at INTEGER NOT NULL);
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
        }
        else if (version != 1) { throw new InvalidDataException($"Inbox store schema {version} is not supported."); }
        Exec("INSERT OR IGNORE INTO meta VALUES('body-key', $0)", protect(RandomNumberGenerator.GetBytes(32), false));
        key = protect(Scalar<byte[]>("SELECT value FROM meta WHERE name = 'body-key'")!, true);
    }

    // §2 admission: dedup first, then bounds and the sequence window. No capacity check until a2b.
    public (Receipt? Receipt, string? Refused) Admit(Envelope env)
    {
        var (f, id) = (env.Fields, env.Fields.OperationId);
        lock (gate)
        {
            using var t = Begin();
            if (Scalar<string>("SELECT fingerprint FROM operations WHERE id = $0", id) is { } fingerprint)
            { return (fingerprint == env.Fingerprint ? Outcome(id)!.Value.Receipt : new Receipt(IdentityConflict), null); }
            if (f.Account != account) { return (null, "account-mismatch"); }
            if (!Fits(f.Destination.LogicalSessionId, MaxNameBytes) || !Fits(env.Origin.Host, MaxNameBytes) || !Fits(env.Origin.Session, MaxNameBytes))
            { return (null, "field-too-long"); }
            var mark = Watermark(f.StreamId, f.StreamEpoch);
            if (f.SenderSequence <= mark || Scalar<long>("SELECT count(*) FROM ahead WHERE stream = $0 AND epoch = $1 AND seq = $2",
                f.StreamId, f.StreamEpoch, f.SenderSequence) > 0) { return (null, "sequence-closed"); }
            Exec("INSERT INTO operations VALUES($0, $1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14)", id, env.Fingerprint, (int)env.Origin.Kind,
                env.Origin.Host, env.Origin.Session, f.Destination.LogicalSessionId, f.Destination.RuntimeEpoch, f.StreamId, f.StreamEpoch, f.SenderSequence,
                (int)f.Verb, (int)f.Class, f.CreatedAt.UtcTicks, f.ExpiresAt?.UtcTicks, clock().UtcTicks);
            Exec("INSERT INTO bodies VALUES($0, $1)", id, Crypt(id, f.Payload.Span, true));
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

    // §3: the receipt, its history and its outbox row commit in one transaction; a terminal move deletes the body.
    public long Transition(Guid operationId, Receipt next)
    {
        if (!Fits(next.Reason, MaxReasonBytes)) { throw new ArgumentException("The receipt reason is too long.", nameof(next)); }
        lock (gate)
        {
            using var t = Begin();
            var revision = (Scalar<long?>("SELECT revision FROM receipts WHERE op = $0", operationId) ?? throw new KeyNotFoundException("unknown operation")) + 1;
            Record(operationId, next, revision);
            if (next.IsTerminal) { Exec("DELETE FROM bodies WHERE op = $0", operationId); }
            Commit();
            return revision;
        }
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
    public bool AckOutcome(Guid operationId, string fingerprint, long finalRevision)
    {
        lock (gate)
        {
            if (Outcome(operationId) is not { Receipt.IsTerminal: true } o || o.Revision != finalRevision
                || Scalar<string>("SELECT fingerprint FROM operations WHERE id = $0", operationId) != fingerprint) { return false; }
            Exec("UPDATE receipts SET acked = 1 WHERE op = $0", operationId);
            return true;
        }
    }

    public (Receipt Receipt, long Revision, bool Acked)? Outcome(Guid operationId) => Rows<(Receipt, long, bool)?>("SELECT state, reconciling, reason," +
        " revision, acked FROM receipts WHERE op = $0", r => (new((ReceiptState)r.GetInt32(0), r.GetBoolean(1), r.IsDBNull(2) ? null : r.GetString(2)),
        r.GetInt64(3), r.GetBoolean(4)), operationId).SingleOrDefault();

    public byte[]? Body(Guid operationId) { lock (gate) { return Scalar<byte[]>("SELECT data FROM bodies WHERE op = $0", operationId) is { } data ? Crypt(operationId, data, false) : null; } }

    public long Watermark(Guid stream, long epoch) { lock (gate) { return Scalar<long?>("SELECT mark FROM windows WHERE stream = $0 AND epoch = $1", stream, epoch) ?? 0; } }

    public IReadOnlyList<(long Cursor, Guid Op, long Revision, ReceiptState State)> Outbox(long after) =>
        Rows("SELECT cursor, op, revision, state FROM outbox WHERE cursor > $0 ORDER BY cursor", r => (r.GetInt64(0), r.GetGuid(1), r.GetInt64(2), (ReceiptState)r.GetInt32(3)), after);

    public IReadOnlyList<ReceiptState> History(Guid operationId) =>
        Rows("SELECT state FROM receipt_history WHERE op = $0 ORDER BY revision", r => (ReceiptState)r.GetInt32(0), operationId);

    // AES-GCM: nonce | tag | ciphertext, a fresh nonce per row, the operation ID as associated data.
    byte[] Crypt(Guid id, ReadOnlySpan<byte> input, bool seal)
    {
        var output = new byte[seal ? Sealing + input.Length : input.Length - Sealing];
        using var gcm = new AesGcm(key, 16);
        if (seal) { RandomNumberGenerator.Fill(output.AsSpan(0, 12)); gcm.Encrypt(output.AsSpan(0, 12), input, output.AsSpan(Sealing), output.AsSpan(12, 16), id.ToByteArray()); }
        else { gcm.Decrypt(input[..12], input[Sealing..], input[12..Sealing], output, id.ToByteArray()); }
        return output;
    }

    [SupportedOSPlatform("windows")]
    static byte[] Dpapi(byte[] bytes, bool unprotect) => unprotect
        ? ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.CurrentUser) : ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);

    sealed class Scope(InboxStore store) : IDisposable { public void Dispose() { store.tx?.Dispose(); store.tx = null; } }

    Scope Begin() { tx = db.BeginTransaction(); return new(this); }

    void Commit()
    {
        tx!.Commit();
        tx.Dispose();
        tx = null;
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

    public void Dispose() { lock (gate) { tx?.Dispose(); db.Dispose(); } }
}
