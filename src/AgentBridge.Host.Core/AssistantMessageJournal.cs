using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Host.Core;

internal sealed record AssistantMessageReceipt(string Session, long Sequence, int TurnIndex, long Offset, string TextHash, DateTimeOffset At);

internal sealed class AssistantMessageJournal : IDisposable
{
    static readonly JsonSerializerOptions ReceiptJson = new() { RespectRequiredConstructorParameters = true };
    sealed class Ledger
    {
        public readonly List<AssistantMessageReceipt> Receipts = [];
        public readonly Dictionary<long, AssistantMessageReceipt> Offsets = [];
        public int Durable;
    }

    readonly Dictionary<string, Ledger> _sessions = new(StringComparer.Ordinal);
    readonly Action<string> _log;
    readonly Action<byte[]> _append;
    readonly FileStream? _file, _lease;
    bool _failed;

    public AssistantMessageJournal(string path, Action<string> log)
    {
        _log = log;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            // Unix maps every shared FileShare to a shared flock, so only this exclusive lease keeps a second writer out.
            _lease = new(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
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
            while (reader.ReadLine() is { } line)
            {
                Add(JsonSerializer.Deserialize<AssistantMessageReceipt>(line, ReceiptJson) ?? throw Failure("invalid-record"));
            }
            _file.Position = _file.Length;
            _append = bytes => _file.Write(bytes);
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
        (_append, _log) = (append, log);
        foreach (var receipt in receipts) { Add(receipt); }
    }

    public IReadOnlyList<AssistantMessageReceipt> Read(string session) =>
        _sessions.TryGetValue(session, out var ledger) ? [.. ledger.Receipts.Take(ledger.Durable)] : [];

    public void Record(string session, int turnIndex, long offset, string text, DateTimeOffset at, bool deferFlush = false)
    {
        if (_failed) { throw Failure("write-failed"); }
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        if (_sessions.TryGetValue(session, out var ledger) && ledger.Offsets.TryGetValue(offset, out var existing))
        {
            if (existing.TextHash != hash) { throw Failure("hash-mismatch"); }
            if (existing.TurnIndex != turnIndex || existing.At != at) { throw Failure("order-mismatch"); }
            return;
        }
        var receipt = new AssistantMessageReceipt(session, (ledger?.Receipts.Count ?? 0) + 1L, turnIndex, offset, hash, at);
        Validate(receipt, ledger);
        Write(() => _append(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(receipt) + "\n")));
        Add(receipt, durable: false);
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
        if (_sessions.Values.All(l => l.Durable == l.Receipts.Count)) { return; }
        Write(() => _file?.Flush(flushToDisk: true));
        foreach (var ledger in _sessions.Values) { ledger.Durable = ledger.Receipts.Count; }
    }

    public void VerifyReplay(string session, ISet<long> observed)
    {
        if (!_sessions.TryGetValue(session, out var ledger) || ledger.Receipts.All(r => observed.Contains(r.Offset))) { return; }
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
        if (string.IsNullOrEmpty(receipt.Session) || receipt.Sequence != (ledger?.Receipts.Count ?? 0) + 1L
            || receipt.TurnIndex < 0 || receipt.Offset < 0 || receipt.At == default
            || receipt.TextHash is not { Length: 64 } hash || hash.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
            || (ledger?.Receipts.LastOrDefault() is { } last && (receipt.Offset <= last.Offset || receipt.TurnIndex < last.TurnIndex)))
        {
            throw Failure("invalid-record");
        }
    }

    InvalidDataException Failure(string reason)
    {
        _log("assistant receipt journal: " + reason);
        return new("Assistant receipt evidence is incomplete or inconsistent.");
    }

    public void Dispose() { try { _file?.Dispose(); } finally { _lease?.Dispose(); } }
}
