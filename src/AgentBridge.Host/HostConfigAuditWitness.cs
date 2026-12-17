using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Transport;

namespace AgentBridge.Host;

internal interface IHostConfigJournalWitness
{
    bool Check(string? digest, int sequence);
    Guid? Reserve(HostConfigEvent entry, string digest, int sequence);
    bool Complete(Guid operation);
}

// Kept outside the snapshot pair: replaying or removing that pair cannot erase this audit.
internal sealed class HostConfigAuditWitness : IHostConfigJournalWitness
{
    internal const string FolderName = "host-config-audit", FileName = "witness.bin";
    const int MaxBytes = 1024 * 1024;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true, MaxDepth = 12
    };
    sealed record Row(Guid Operation, int Sequence, string Digest, HostConfigEvent Event, string Status);
    sealed record State(int V, Row[] Rows);
    readonly string path;
    readonly P256KeyPair key;
    readonly Action<string> log;
    readonly Action<string, byte[]> write;

    internal HostConfigAuditWitness(string profileFolder, P256KeyPair key, Action<string> log,
        Action<string, byte[]>? write = null)
    {
        path = Path.Combine(Path.GetFullPath(profileFolder), FolderName, FileName);
        this.key = key; this.log = log;
        this.write = write ?? ((file, bytes) => DeviceMacFile.Write(file, bytes, log));
    }

    public bool Check(string? digest, int sequence) => Guard(() =>
    {
        var state = Read();
        return sequence == 0 ? digest is null && state.Rows.Length == 0
            : state.Rows.Length == sequence && state.Rows[^1] is { Status: "recorded" } last && last.Digest == digest;
    });

    public Guid? Reserve(HostConfigEvent entry, string digest, int sequence)
    {
        Guid? operation = null;
        var saved = Guard(() =>
        {
            var state = Read();
            if (sequence != state.Rows.Length + 1 || state.Rows.LastOrDefault()?.Status == "reserved") { return false; }
            var row = new Row(Guid.NewGuid(), sequence, digest, entry, "reserved");
            Save(state with { Rows = [.. state.Rows, row] });
            operation = row.Operation;
            return true;
        });
        return saved ? operation : null;
    }

    public bool Complete(Guid operation) => Guard(() =>
    {
        var state = Read();
        if (state.Rows.LastOrDefault() is not { Status: "reserved" } row || row.Operation != operation) { return false; }
        Save(state with { Rows = [.. state.Rows[..^1], row with { Status = "recorded" }] });
        return true;
    });

    State Read()
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || !DeviceMacFile.IsPrivate(path))
            { throw new InvalidDataException("audit witness is not private"); }
            using var stream = File.OpenRead(path);
            if (stream.Length is < 32 or > MaxBytes) { throw new InvalidDataException("audit witness size"); }
            var bytes = new byte[(int)stream.Length]; stream.ReadExactly(bytes);
            var body = bytes[32..];
            if (!CryptographicOperations.FixedTimeEquals(bytes.AsSpan(0, 32), Mac(body)))
            { throw new InvalidDataException("audit witness authentication"); }
            var state = JsonSerializer.Deserialize<State>(body, Json) ?? throw new InvalidDataException("missing audit witness");
            return Valid(state) ? state : throw new InvalidDataException("invalid audit witness history");
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return new(1, []); }
    }

    static bool Valid(State state) => state.V == 1 && state.Rows is { Length: > 0 and <= HostConfigJournal.MaxEvents }
        && !state.Rows.Where((row, i) => row is null || row.Operation == Guid.Empty || row.Sequence != i + 1
            || !HostConfigJournal.Digest(row.Digest) || row.Status is not ("reserved" or "recorded")
            || i < state.Rows.Length - 1 && row.Status != "recorded").Any()
        && state.Rows.Select(r => r.Operation).Distinct().Count() == state.Rows.Length
        && HostConfigJournal.ValidHistory(state.Rows.Select(r => r.Event).ToArray());

    void Save(State state)
    {
        if (!Valid(state)) { throw new InvalidDataException("invalid audit witness transition"); }
        var body = JsonSerializer.SerializeToUtf8Bytes(state, Json);
        if (body.Length > MaxBytes - 32) { throw new InvalidDataException("audit witness is full"); }
        write(path, [.. Mac(body), .. body]);
    }

    bool Guard(Func<bool> operation)
    {
        try { return operation(); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
            or CryptographicException or JsonException or System.Security.SecurityException)
        {
            log($"host config audit witness unavailable ({e.GetType().Name}); no success may be reported");
            return false;
        }
    }

    byte[] Mac(byte[] body) => DeviceMacFile.Mac(body, key, "agent-bridge host config audit witness v1"u8);
}
