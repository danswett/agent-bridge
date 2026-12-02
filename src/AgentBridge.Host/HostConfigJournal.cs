using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

public sealed record HostConfigIntent(Guid Request, string Device, string PayloadSha256, string BeforeRevision,
    bool FilePresent, bool ParentPresent, bool? Before, bool? Value, DateTimeOffset At, Guid? UndoOf = null);
public sealed record HostConfigEvent(HostConfigIntent Intent, string Phase, string? AfterRevision = null);

// Durable evidence for laneDelivery only. Nothing here authorizes a person, writes config or executes an undo.
public sealed class HostConfigJournal
{
    public const string FolderName = "host-config-changes", FileName = "journal.bin", HeadName = "head.bin";
    public const int MaxBytes = 256 * 1024, MaxEvents = 512;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, MaxDepth = 8
    };
    sealed record State(int V, HostConfigEvent[] Events);
    sealed record Head(int V, int Sequence, string Digest);
    readonly string folder, path, headPath;
    readonly P256KeyPair key;
    readonly Action<string> log;
    readonly Action<string, byte[]> write;
    readonly int maxBytes;
    readonly IHostConfigJournalWitness? witness;
    bool failed;

    public HostConfigJournal(string profileFolder, P256KeyPair key, Action<string> log)
        : this(profileFolder, key, log, null, witness: new HostConfigAuditWitness(profileFolder, key, log)) { }
    internal HostConfigJournal(string profileFolder, P256KeyPair key, Action<string> log, Action<string, byte[]>? write,
        int maxBytes = MaxBytes, IHostConfigJournalWitness? witness = null)
    {
        if (maxBytes is < 32 or > MaxBytes) { throw new ArgumentOutOfRangeException(nameof(maxBytes)); }
        this.maxBytes = maxBytes;
        this.witness = witness;
        folder = Path.Combine(Path.GetFullPath(profileFolder), FolderName);
        path = Path.Combine(folder, FileName); headPath = Path.Combine(folder, HeadName);
        this.key = key; this.log = log;
        this.write = write ?? ((file, bytes) => DeviceMacFile.Write(file, bytes, log));
    }

    public (HostConfigEvent? Event, string? Problem) Prepare(HostConfigIntent intent) => Transaction(state =>
    {
        if (!Valid(intent)) { return (null, null, "invalid-intent"); }
        var existing = state.Events.LastOrDefault(e => e.Intent.Request == intent.Request);
        if (existing is not null) { return (null, existing, existing.Intent == intent ? null : "request-conflict"); }
        if (Pending(state.Events)) { return (null, null, "journal-unresolved"); }
        var entry = new HostConfigEvent(intent, "prepared");
        return (entry, entry, null);
    });

    public (HostConfigEvent? Event, string? Problem) Complete(Guid request, string phase, string? afterRevision = null) =>
        Transaction(state =>
        {
            if (phase is not ("applied" or "failed" or "unconfirmed")
                || (phase == "applied" ? !Digest(afterRevision) : afterRevision is not null))
            { return (null, null, "invalid-terminal"); }
            var existing = state.Events.LastOrDefault(e => e.Intent.Request == request);
            if (existing is null) { return (null, null, "request-not-found"); }
            var entry = existing with { Phase = phase, AfterRevision = afterRevision };
            if (existing.Phase != "prepared")
            { return (null, existing, existing == entry ? null : "request-conflict"); }
            return (entry, entry, null);
        });

    public (HostConfigEvent[]? Events, string? Problem) History()
    {
        HostConfigEvent[]? events = null;
        var result = Transaction(state => { events = state.Events; return (null, null, null); });
        return (result.Problem is null ? events : null, result.Problem);
    }

    (HostConfigEvent? Event, string? Problem) Transaction(
        Func<State, (HostConfigEvent? Append, HostConfigEvent? Event, string? Problem)> change)
    {
        if (failed) { return (null, "journal-unavailable"); }
        try
        {
            PrivateFolder.Ensure(folder);
            using var held = AgentAuditLog.Lock(path);
            if (failed) { return (null, "journal-unavailable"); }
            var state = Load();
            var (append, entry, problem) = change(state);
            if (problem is not null) { return (null, problem); }
            if (append is null) { return (entry, null); }
            if (state.Events.Length >= MaxEvents) { return (null, "journal-full"); }
            var next = state with { Events = [.. state.Events, append] };
            var body = JsonSerializer.SerializeToUtf8Bytes(next, Json);
            var reserve = append.Phase == "prepared" ? JsonSerializer.SerializeToUtf8Bytes(
                append with { Phase = "applied", AfterRevision = new('f', 64) }, Json).Length + 1 : 0;
            if (body.Length > maxBytes - 32 - reserve) { return (null, "journal-full"); }
            var head = JsonSerializer.SerializeToUtf8Bytes(new Head(1, next.Events.Length, Hash(body)), Json);
            var operation = witness?.Reserve(append, Hash(body), next.Events.Length);
            if (witness is not null && (operation is null || operation == Guid.Empty))
            { throw new IOException("audit witness did not reserve the snapshot"); }
            write(path, Seal(body, false));
            write(headPath, Seal(head, true));
            if (witness is { } audit && (operation is not { } id || !audit.Complete(id)))
            { throw new IOException("audit witness did not commit the snapshot"); }
            return (entry, null);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException
            or JsonException or System.Security.SecurityException)
        {
            failed = true;
            log($"host config journal unavailable ({e.GetType().Name}); no change or undo may be authorized by it");
            return (null, "journal-unavailable");
        }
    }

    State Load()
    {
        var body = Read(path, maxBytes, false);
        var headBody = Read(headPath, 512, true);
        if (body is null && headBody is null)
        {
            if (witness?.Check(null, 0) == false) { throw new InvalidDataException("missing witnessed snapshot"); }
            return new(1, []);
        }
        if (body is null || headBody is null) { throw new InvalidDataException("missing journal evidence"); }
        var state = JsonSerializer.Deserialize<State>(body, Json) ?? throw new InvalidDataException("missing journal");
        var head = JsonSerializer.Deserialize<Head>(headBody, Json) ?? throw new InvalidDataException("missing journal head");
        var digest = Hash(body);
        if (state.V != 1 || head.V != 1 || state.Events is not { Length: > 0 and <= MaxEvents }
            || head.Sequence != state.Events.Length || head.Digest != digest
            || !ValidHistory(state.Events) || witness?.Check(digest, state.Events.Length) == false)
        { throw new InvalidDataException("unverified journal history"); }
        return state;
    }

    byte[]? Read(string file, int maximum, bool head)
    {
        try
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0 || !DeviceMacFile.IsPrivate(file))
            { throw new InvalidDataException("journal is not private"); }
            using var stream = File.OpenRead(file);
            if (stream.Length is < 32 || stream.Length > maximum) { throw new InvalidDataException("journal size"); }
            var bytes = new byte[(int)stream.Length]; stream.ReadExactly(bytes);
            var body = bytes[32..];
            if (!CryptographicOperations.FixedTimeEquals(bytes.AsSpan(0, 32), Mac(body, head)))
            { throw new InvalidDataException("journal authentication"); }
            return body;
        }
        catch (FileNotFoundException) { return null; }
    }

    internal static bool ValidHistory(HostConfigEvent[] events)
    {
        var latest = new Dictionary<Guid, HostConfigEvent>();
        foreach (var entry in events)
        {
            if (entry?.Intent is not { } intent || !Valid(intent)) { return false; }
            latest.TryGetValue(intent.Request, out var previous);
            if (entry.Phase == "prepared")
            {
                if (previous is not null || Pending(latest.Values) || entry.AfterRevision is not null) { return false; }
            }
            else if (previous is not { Phase: "prepared" } || previous.Intent != intent
                || entry.Phase is not ("applied" or "failed" or "unconfirmed")
                || (entry.Phase == "applied" ? !Digest(entry.AfterRevision) : entry.AfterRevision is not null))
            { return false; }
            latest[intent.Request] = entry;
        }
        return true;
    }

    static bool Pending(IEnumerable<HostConfigEvent> events) =>
        events.GroupBy(e => e.Intent.Request).Any(g => g.Last().Phase is "prepared" or "unconfirmed");
    static bool Valid(HostConfigIntent intent) => intent.Request != Guid.Empty && TransferProtocol.IsDeviceId(intent.Device)
        && Digest(intent.PayloadSha256) && Digest(intent.BeforeRevision) && intent.At > DateTimeOffset.UnixEpoch
        && (intent.UndoOf is null || intent.UndoOf != Guid.Empty && intent.UndoOf != intent.Request)
        && (intent.FilePresent || !intent.ParentPresent) && (intent.ParentPresent || intent.Before is null);
    internal static bool Digest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
    static string Hash(byte[] body) => Convert.ToHexStringLower(SHA256.HashData(body));
    byte[] Mac(byte[] body, bool head) => DeviceMacFile.Mac(body, key,
        head ? "agent-bridge host config journal head v1"u8 : "agent-bridge host config journal v1"u8);
    byte[] Seal(byte[] body, bool head) => [.. Mac(body, head), .. body];
}
