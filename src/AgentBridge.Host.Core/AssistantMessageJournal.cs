using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Host.Core;

internal sealed record AssistantMessageReceipt(string Session, long Sequence, int TurnIndex, long Offset, string TextHash, DateTimeOffset At);

// Stands in for a session's receipts 1..Covered once compaction folds them (#6429): the last one's turn,
// offset and time, and in TextHash a hash chain over all of them, so a full replay still proves the folded
// prefix. It is stored as that session's receipt 1 and later ones renumber from 2, so a build without
// checkpoints still loads the journal (and logs the folded prefix as inconsistent) rather than refusing it.
// What a history reader is told of a session's replies (#9100): how many are durable, and the hash and time of
// the newest with words, as a history page shows it (trimmed). Never the text.
internal sealed record ReplyMark(long Count, string? TextHash, DateTimeOffset? At);

internal sealed record AssistantReceiptCheckpoint(string Session, long Sequence, int TurnIndex, long Offset, string TextHash, DateTimeOffset At, long Covered);

internal sealed class AssistantMessageJournal : IDisposable
{
    static readonly JsonSerializerOptions ReceiptJson = new() { RespectRequiredConstructorParameters = true };
    static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    sealed class Ledger
    {
        public AssistantReceiptCheckpoint? Checkpoint;
        public readonly List<AssistantMessageReceipt> Receipts = [];
        public readonly Dictionary<long, AssistantMessageReceipt> Offsets = [];
        public int Durable;
        public DateTimeOffset Touched;
        public long Replayed;
        public string? ReplayChain;
        public bool ReplayProved;
        public (string Hash, DateTimeOffset At)? Worded;
        public long Count => (Checkpoint?.Covered ?? 0) + Receipts.Count;
        public long Shift => Checkpoint is { } c ? c.Covered - 1 : 0;
    }

    readonly Dictionary<string, Ledger> _sessions = new(StringComparer.Ordinal);
    // Read by history off the pass; written only as receipts become durable or are re-proved.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, ReplyMark> _marks = new(StringComparer.Ordinal);
    readonly HashSet<string> _replaying = new(StringComparer.Ordinal), _deferred = new(StringComparer.Ordinal);
    readonly Action<string> _log;
    readonly Action<byte[]> _append;
    readonly TimeProvider _time;
    readonly string? _path;
    readonly FileStream? _lease;
    readonly int _detail, _minLines;
    FileStream? _file;
    long _lines, _compactAt;
    bool _failed;

    // Keeps the newest `detail` receipts per session and folds older ones into its checkpoint, rewriting the
    // file each time it doubles, so message growth is bounded without losing a session's last evidence.
    public AssistantMessageJournal(string path, Action<string> log, TimeProvider? time = null, int detail = 16, int compactLines = 4096)
    {
        (_log, _time, _path, _detail, _minLines, _compactAt) = (log, time ?? TimeProvider.System, path, detail, compactLines, compactLines);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            // Unix maps every shared FileShare to a shared flock, so only this exclusive lease keeps a second writer out.
            _lease = new(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            // A crash before its rename leaves an image that never became the journal.
            File.Delete(path + ".compact");
            _file = new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            _file.Position = Math.Max(0, _file.Length - 1);
            if (_file.Length > 0 && _file.ReadByte() != '\n')
            {
                // An unterminated append was never acknowledged; replay rebuilds it.
                while (_file.Position > 0)
                {
                    _file.Position = Math.Max(0, _file.Position - 2);
                    if (_file.ReadByte() == '\n') { break; }
                    if (_file.Position == 1) { _file.Position = 0; break; }
                }
                _file.SetLength(_file.Position);
                _file.Flush(flushToDisk: true);
                log("assistant receipt journal: torn-tail-recovered");
            }
            _file.Position = 0;
            using var reader = new StreamReader(_file, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            while (reader.ReadLine() is { } line) { Load(line); _lines++; }
            // Message timestamps do not say when a session last replayed; grant loaded detail a fresh retention window.
            foreach (var ledger in _sessions.Values) { ledger.Touched = _time.GetUtcNow(); }
            _file.Position = _file.Length;
            _append = bytes => _file!.Write(bytes);
            Publish();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or DecoderFallbackException)
        {
            try { _file?.Dispose(); } finally { _lease?.Dispose(); }
            log("assistant receipt journal: load-failed");
            throw;
        }
    }

    internal AssistantMessageJournal(IEnumerable<AssistantMessageReceipt> receipts, Action<byte[]> append, Action<string> log)
    {
        (_append, _log, _time) = (append, log, TimeProvider.System);
        foreach (var receipt in receipts) { Add(receipt); }
        Publish();
    }

    void Load(string line)
    {
        var e = JsonSerializer.Deserialize<JsonElement>(line);
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(nameof(AssistantReceiptCheckpoint.Covered), out _))
        {
            var receipt = e.Deserialize<AssistantMessageReceipt>(ReceiptJson) ?? throw Failure("invalid-record");
            Add(_sessions.TryGetValue(receipt.Session ?? "", out var ledger) ? receipt with { Sequence = receipt.Sequence + ledger.Shift } : receipt);
            return;
        }
        var c = e.Deserialize<AssistantReceiptCheckpoint>(ReceiptJson) ?? throw Failure("invalid-record");
        // Only a session's first record may be its checkpoint.
        if (string.IsNullOrEmpty(c.Session) || _sessions.ContainsKey(c.Session) || c.Sequence != 1 || c.Covered < 1 || c.TurnIndex < 0
            || c.Offset < 0 || c.At == default || !IsHash(c.TextHash)) { throw Failure("invalid-record"); }
        _sessions.Add(c.Session, new() { Checkpoint = c });
    }

    public ReplyMark? Latest(string session) => _marks.TryGetValue(session, out var mark) ? mark : null;

    void Publish()
    {
        foreach (var (session, ledger) in _sessions) { Publish(session, ledger); }
    }

    void Publish(string session, Ledger ledger) =>
        _marks[session] = new((ledger.Checkpoint?.Covered ?? 0) + ledger.Durable, ledger.Worded?.Hash, ledger.Worded?.At);

    // History shows a reply trimmed, and none for one with no words.
    static (string, DateTimeOffset)? Words(string text, DateTimeOffset at) =>
        string.IsNullOrWhiteSpace(text) ? null : (Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.Trim()))), at);

    public IReadOnlyList<AssistantMessageReceipt> Read(string session) =>
        _sessions.TryGetValue(session, out var ledger) ? [.. ledger.Receipts.Take(ledger.Durable)] : [];

    public void Record(string session, int turnIndex, long offset, string text, DateTimeOffset at, bool deferFlush = false)
    {
        if (_failed) { throw Failure("write-failed"); }
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        var now = _time.GetUtcNow();
        var words = Words(text, at);
        if (_sessions.TryGetValue(session, out var ledger)) { ledger.Touched = now; }
        if (ledger?.Checkpoint is { } checkpoint && offset <= checkpoint.Offset)
        {
            ledger.ReplayChain = Chain(ledger.ReplayChain, new(session, ++ledger.Replayed, turnIndex, offset, hash, at));
            ledger.Worded = words ?? ledger.Worded;
            if (offset < checkpoint.Offset) { return; }
            if (ledger.Replayed != checkpoint.Covered || ledger.ReplayChain != checkpoint.TextHash) { throw Failure(ledger.Replayed == checkpoint.Covered ? "hash-mismatch" : "missing-message"); }
            ledger.ReplayProved = true;
            Publish(session, ledger);
            return;
        }
        if (ledger is not null && ledger.Offsets.TryGetValue(offset, out var existing))
        {
            if (existing.TextHash != hash) { throw Failure("hash-mismatch"); }
            if (existing.TurnIndex != turnIndex || existing.At != at) { throw Failure("order-mismatch"); }
            ledger.Worded = words ?? ledger.Worded;
            Publish(session, ledger);
            return;
        }
        var receipt = new AssistantMessageReceipt(session, (ledger?.Count ?? 0) + 1L, turnIndex, offset, hash, at);
        Validate(receipt, ledger);
        Write(() => _append(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(receipt with { Sequence = receipt.Sequence - (ledger?.Shift ?? 0) }) + "\n")));
        _lines++;
        Add(receipt, durable: false);
        _sessions[session].Touched = now;
        _sessions[session].Worded = words ?? _sessions[session].Worded;
        if (!deferFlush) { Flush(); }
    }

    void Write(Action write)
    {
        try { write(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _failed = true;
            _log("assistant receipt journal: write-failed");
            throw;
        }
    }

    public void Flush()
    {
        if (_failed) { throw Failure("write-failed"); }
        if (_sessions.Values.Any(l => l.Durable != l.Receipts.Count))
        {
            Write(() => _file?.Flush(flushToDisk: true));
            foreach (var ledger in _sessions.Values) { ledger.Durable = ledger.Receipts.Count; }
        }
        Publish();
        if (_file is not null && _lines >= _compactAt) { Compact(); }
    }

    // Idle detail can expire, but the checkpoint remains until an authoritative acknowledgement/transfer exists.
    // The image is written beside the journal and renamed over it, so a crash keeps one whole file.
    void Compact()
    {
        var horizon = _time.GetUtcNow() - Retention;
        var plan = new List<(Ledger Ledger, int Fold, AssistantReceiptCheckpoint? Checkpoint)>();
        var image = new StringBuilder();
        long lines = 0;
        foreach (var (session, ledger) in _sessions)
        {
            var detail = ledger.Touched < horizon ? 0 : _detail;
            // A pass in progress keeps its receipts until it ends, so it is never half proved by a moved checkpoint.
            var fold = _replaying.Contains(session) ? 0 : Math.Max(0, ledger.Receipts.Count - detail);
            if (_replaying.Contains(session) && ledger.Receipts.Count > detail) { _deferred.Add(session); }
            var checkpoint = ledger.Checkpoint;
            foreach (var r in ledger.Receipts.Take(fold)) { checkpoint = new(session, 1, r.TurnIndex, r.Offset, Chain(checkpoint?.TextHash, r), r.At, r.Sequence); }
            plan.Add((ledger, fold, checkpoint));
            if (checkpoint is not null) { image.Append(JsonSerializer.Serialize(checkpoint)).Append('\n'); lines++; }
            foreach (var r in ledger.Receipts.Skip(fold)) { image.Append(JsonSerializer.Serialize(r with { Sequence = r.Sequence - (checkpoint?.Covered - 1 ?? 0) })).Append('\n'); lines++; }
        }
        // A deferred pass re-arms compaction when it ends.
        if (plan.All(p => p.Fold == 0)) { _compactAt = Math.Max(_minLines, 2 * _lines); return; }
        var temp = _path + ".compact";
        var renamed = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.UTF8.GetBytes(image.ToString()));
                stream.Flush(flushToDisk: true);
            }
            _file!.Dispose();
            _file = null;
            File.Move(temp, _path!, overwrite: true);
            renamed = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); } catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
            _log("assistant receipt journal: compact-failed");
        }
        try { _file ??= new(_path!, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read); _file.Position = _file.Length; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _failed = true;
            _log("assistant receipt journal: write-failed");
            return;
        }
        if (!renamed) { _compactAt = _lines * 2; return; }
        foreach (var (ledger, fold, checkpoint) in plan)
        {
            foreach (var r in ledger.Receipts.Take(fold)) { ledger.Offsets.Remove(r.Offset); }
            ledger.Receipts.RemoveRange(0, fold);
            (ledger.Checkpoint, ledger.Durable) = (checkpoint, ledger.Receipts.Count);
        }
        (_lines, _compactAt) = (lines, Math.Max(_minLines, 2 * lines));
    }

    // Starts a full pass over the session's transcript: the folded prefix must be re-proved by this pass.
    public void BeginReplay(string session)
    {
        _replaying.Add(session);
        if (_sessions.TryGetValue(session, out var ledger)) { (ledger.Touched, ledger.Replayed, ledger.ReplayChain, ledger.ReplayProved) = (_time.GetUtcNow(), 0, null, false); }
    }

    public void EndReplay(string session)
    {
        _replaying.Remove(session);
        if (_deferred.Remove(session)) { _compactAt = _minLines; }
    }

    public void VerifyReplay(string session, ISet<long> observed)
    {
        EndReplay(session);
        if (!_sessions.TryGetValue(session, out var ledger)
            || ((ledger.Checkpoint is null || ledger.ReplayProved) && ledger.Receipts.All(r => observed.Contains(r.Offset)))) { return; }
        throw Failure("missing-message");
    }

    void Add(AssistantMessageReceipt receipt, bool durable = true)
    {
        if (string.IsNullOrEmpty(receipt.Session)) { throw Failure("invalid-record"); }
        _sessions.TryGetValue(receipt.Session, out var ledger);
        Validate(receipt, ledger);
        if (ledger is null) { _sessions.Add(receipt.Session, ledger = new()); }
        ledger.Receipts.Add(receipt);
        ledger.Offsets.Add(receipt.Offset, receipt);
        if (durable) { ledger.Durable = ledger.Receipts.Count; }
    }

    void Validate(AssistantMessageReceipt receipt, Ledger? ledger)
    {
        (long Offset, int Turn)? last = ledger?.Receipts.LastOrDefault() is { } r ? (r.Offset, r.TurnIndex) : ledger?.Checkpoint is { } c ? (c.Offset, c.TurnIndex) : null;
        if (string.IsNullOrEmpty(receipt.Session) || receipt.Sequence != (ledger?.Count ?? 0) + 1L
            || receipt.TurnIndex < 0 || receipt.Offset < 0 || receipt.At == default || !IsHash(receipt.TextHash)
            || (last is { } l && (receipt.Offset <= l.Offset || receipt.TurnIndex < l.Turn)))
        {
            throw Failure("invalid-record");
        }
    }

    static bool IsHash(string? hash) => hash is { Length: 64 } && hash.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    static string Chain(string? previous, AssistantMessageReceipt r) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Create(CultureInfo.InvariantCulture, $"{previous}\n{r.Sequence}\n{r.TurnIndex}\n{r.Offset}\n{r.TextHash}\n{r.At.UtcTicks}"))));

    InvalidDataException Failure(string reason)
    {
        _log("assistant receipt journal: " + reason);
        return new("Assistant receipt evidence is incomplete or inconsistent.");
    }

    public void Dispose() { try { _file?.Dispose(); } finally { _lease?.Dispose(); } }
}
