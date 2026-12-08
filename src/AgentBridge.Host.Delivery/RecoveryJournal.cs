using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery;

internal enum RecoveryDenial { None, Invalid, Duplicate, Repeated, Exhausted, Stale, Unconfirmed, Full, Audit }
internal sealed record RecoveryDecision(RecoveryDenial Stop, int Attempt = 0);

internal sealed class RecoveryJournal
{
    internal const int MaxEntries = 512;
    internal const int MaxBytes = 256 * 1024;
    static readonly TimeSpan Window = TimeSpan.FromMinutes(30);
    static readonly JsonSerializerOptions Json = new() { RespectRequiredConstructorParameters = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    sealed record Row(Guid Session, Guid Error, string Fingerprint, DateTimeOffset At, bool Repeated, Guid? Request, DateTimeOffset? ClaimedAt, AnswerOutcome? Outcome);
    sealed record Data(int Version, DateTimeOffset Watermark, List<Row> Rows);
    readonly string path;
    readonly TimeProvider time;
    readonly Action<string> log;
    readonly object gate = new();
    DateTimeOffset last;
    bool broken;

    // createNew is only for explicit first provisioning, never missing-history recovery.
    public RecoveryJournal(string path, TimeProvider time, Action<string> log, bool createNew = false)
    {
        this.path = Path.GetFullPath(path); this.time = time; this.log = log;
        last = time.GetUtcNow();
        if (!createNew) { return; }
        try
        {
            using var lease = Lease();
            using var stream = AttemptLedger.Transient(() => new FileStream(this.path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough));
            JsonSerializer.Serialize(stream, new Data(1, last, []), Json);
            stream.Flush(flushToDisk: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { broken = true; Report(new(RecoveryDenial.Audit)); }
    }

    public RecoveryDecision Observe(Guid session, Guid error, string fingerprint, DateTimeOffset at)
    {
        if (session == Guid.Empty || error == Guid.Empty || !ValidHash(fingerprint)) { return Report(new(RecoveryDenial.Invalid)); }
        fingerprint = fingerprint.ToUpperInvariant();
        return Access((data, now) =>
        {
            if (at == default || at > now || now - at > Window) { return (new(RecoveryDenial.Stale), false); }
            if (data.Rows.Find(r => r.Session == session && r.Error == error) is { } old)
            {
                if (old.Fingerprint != fingerprint || old.At != at) { throw new JsonException("changed recovery event identity"); }
                return (new(old.Repeated ? RecoveryDenial.Repeated : RecoveryDenial.None), false);
            }
            if (data.Rows.Count >= MaxEntries) { return (new(RecoveryDenial.Full), false); }
            var repeated = data.Rows.Any(r => r.Session == session && r.Fingerprint == fingerprint && now - r.At <= Window);
            data.Rows.Add(new(session, error, fingerprint, at, repeated, null, null, null));
            return (new(repeated ? RecoveryDenial.Repeated : RecoveryDenial.None), true);
        });
    }

    public RecoveryDecision Claim(Guid session, Guid error, Guid request)
    {
        if (session == Guid.Empty || error == Guid.Empty || request == Guid.Empty) { return Report(new(RecoveryDenial.Invalid)); }
        return Access((data, now) =>
        {
            var index = data.Rows.FindIndex(r => r.Session == session && r.Error == error);
            if (index < 0) { return (new(RecoveryDenial.Invalid), false); }
            var row = data.Rows[index];
            if (row.Request is not null) { return (new(row.Outcome is null or AnswerOutcome.Unconfirmed ? RecoveryDenial.Unconfirmed : RecoveryDenial.Duplicate), false); }
            if (data.Rows.Any(r => r.Request == request)) { return (new(RecoveryDenial.Duplicate), false); }
            if (row.Repeated) { return (new(RecoveryDenial.Repeated), false); }
            if (now - row.At >= TimeSpan.FromMinutes(5)) { return (new(RecoveryDenial.Stale), false); }
            var spent = data.Rows.Count(r => r.Session == session && r.Request is not null);
            if (spent >= 3) { return (new(RecoveryDenial.Exhausted), false); }
            data.Rows[index] = row with { Request = request, ClaimedAt = now };
            return (new(RecoveryDenial.None, spent + 1), true);
        });
    }

    public RecoveryDecision Complete(Guid request, AnswerOutcome outcome)
    {
        if (request == Guid.Empty || !Enum.IsDefined(outcome)) { return Report(new(RecoveryDenial.Invalid)); }
        return Access((data, _) =>
        {
            var index = data.Rows.FindIndex(r => r.Request == request);
            if (index < 0) { return (new(RecoveryDenial.Invalid), false); }
            var row = data.Rows[index];
            if (row.Outcome is { } first) { return (new(first == outcome ? RecoveryDenial.None : RecoveryDenial.Duplicate), false); }
            data.Rows[index] = row with { Outcome = outcome };
            return (new(RecoveryDenial.None), true);
        });
    }

    RecoveryDecision Access(Func<Data, DateTimeOffset, (RecoveryDecision Result, bool Changed)> action)
    {
        RecoveryDecision result;
        lock (gate)
        {
            if (broken) { result = new(RecoveryDenial.Audit); }
            else
            {
                try
                {
                    using var lease = Lease();
                    var now = time.GetUtcNow();
                    var data = Read(now);
                    var pruned = data.Rows.RemoveAll(r => now - (r.ClaimedAt ?? r.At) > Window) != 0;
                    var change = action(data, now);
                    if (change.Changed || pruned || now > data.Watermark) { Save(data with { Watermark = now }); }
                    last = now;
                    result = change.Result;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
                {
                    broken = true;
                    result = new(RecoveryDenial.Audit);
                }
            }
        }
        return Report(result);
    }

    FileStream Lease() => AttemptLedger.Transient(() => new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));

    Data Read(DateTimeOffset now)
    {
        using var stream = AttemptLedger.Transient(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
        if (stream.Length > MaxBytes) { throw new JsonException("oversized recovery journal"); }
        using var document = JsonDocument.Parse(stream);
        AttemptLedger.CheckUniqueProperties(document.RootElement);
        var data = document.RootElement.Deserialize<Data>(Json) ?? throw new JsonException("empty recovery journal");
        if (data.Version != 1 || data.Watermark == default || data.Watermark > now || now < last || data.Rows is null || data.Rows.Count > MaxEntries
            || data.Rows.Any(r => !Valid(r, data.Watermark))
            || data.Rows.Select(r => (r.Session, r.Error)).Distinct().Count() != data.Rows.Count
            || data.Rows.Where(r => r.Request is not null).Select(r => r.Request).Distinct().Count() != data.Rows.Count(r => r.Request is not null))
        { throw new JsonException("invalid recovery history"); }
        return data;
    }

    static bool ValidHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    static bool Valid(Row row, DateTimeOffset watermark) =>
        row is not null && row.Session != Guid.Empty && row.Error != Guid.Empty && ValidHash(row.Fingerprint)
        && row.Fingerprint == row.Fingerprint.ToUpperInvariant() && row.At != default && row.At <= watermark
        && row.Request != Guid.Empty && (row.Request is null) == (row.ClaimedAt is null)
        && (row.ClaimedAt is not { } claimed || claimed >= row.At && claimed <= watermark)
        && (row.Outcome is null || row.Request is not null && Enum.IsDefined(row.Outcome.Value))
        && (!row.Repeated || row.Request is null);

    void Save(Data data)
    {
        var temp = path + ".tmp";
        using (var stream = AttemptLedger.Transient(() => new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough)))
        {
            JsonSerializer.Serialize(stream, data, Json);
            stream.Flush(flushToDisk: true);
        }
        AttemptLedger.Transient(() => { File.Move(temp, path, overwrite: true); return 0; });
    }

    RecoveryDecision Report(RecoveryDecision result)
    {
        if (result.Stop != RecoveryDenial.None) { log($"automatic recovery journal: {result.Stop}"); }
        return result;
    }
}
