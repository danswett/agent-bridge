using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Transport;

namespace AgentBridge.Host.Lite;

// The fleet flags (#6873, docs/design/fleet-flags.md): the person's fleet-wide messaging and relay-transport switches, kept in the
// profile's fleet-flags.json. Read afresh on every check. No file ever = no restriction; a file that is unreadable, malformed, of an
// unknown v, or gone after being seen in this run = both off until a valid record is written. A flag only ever turns messaging off:
// FleetMode puts it after LiteKill, so "on" never lifts a kill.
public sealed class FleetFlags
{
    public const string FileName = "fleet-flags.json", SetOp = AgentBridge.Protocol.FleetFlagsRead.SetOp, PeerOp = "agent.fleet.flags";
    // The highest version a record may carry (2^53 - 1, exact in every JSON reader); a set past it fails, it never wraps.
    public const long MaxVersion = (1L << 53) - 1;

    public sealed record Record(long Version, bool Messaging, bool Relay, DateTimeOffset? SetAt, string? Origin)
    {
        public static readonly Record Default = new(0, true, true, null, null);
        public object View() => new { v = 1, version = Version, messaging = Messaging ? "on" : "off", relay = Relay ? "on" : "off", setAt = SetAt, origin = Origin };
    }

    readonly string folder, origin;
    readonly TimeProvider time;
    readonly Func<string, string> read;
    int seen;
    // The greatest (version, origin) read, set or applied in this run, under the gate: the next set's floor, and what a peer's record
    // must beat while the file is unreadable, so a corrupted record cannot let an older or equal one roll it back.
    (long Version, string Origin) observed;
    // Held by this host's readers and its Set, so its own reads never block the replacing move and never interleave a set.
    readonly object gate = new();
    // Tests only: runs between a read and what it changes, to force interleavings.
    internal Action? Loaded { get; init; }
    public Action<string>? Log { get; init; }
    readonly SemaphoreSlim pushGate = new(1, 1);
    // Per present peer, the record it last acknowledged holding (or a newer one); a peer that leaves is forgotten, so it is told again on rejoining.
    readonly Dictionary<string, Record> told = new(StringComparer.Ordinal);

    public FleetFlags(string folder, string origin = "", TimeProvider? time = null, Func<string, string>? read = null)
    {
        (this.folder, this.origin, this.time, this.read) = (folder, origin, time ?? TimeProvider.System, read ?? Read);
        // One startup read: anything but a confirmed absence counts as seen (its later loss reads off), and a valid record's version
        // is the floor for the next set even if the record turns unreadable first.
        var startup = Load(folder, this.read);
        (seen, observed) = (startup == Record.Default ? 0 : 1, startup is { Version: > 0 } s ? (s.Version, s.Origin!) : (0, ""));
    }

    public bool MessagingOn => Current()?.Messaging == true;
    public bool RelayOn => Current()?.Relay == true;
    public Record? Snapshot() => Current();

    // What hello says this host reads and enforces now (machine.fleetFlags), from one fresh read: an unreadable record is off.
    public AgentBridge.Protocol.FleetFlagsRead Reading() => Snapshot() switch
    {
        null => new("unreadable", 0, "off", "off"),
        { Version: 0 } => new("unset", 0, "on", "on"),
        var r => new("set", r.Version, r.Messaging ? "on" : "off", r.Relay ? "on" : "off", r.Origin),
    };

    // The one-shot reading, with no state: Default when there is no file, null (off) for anything unclear.
    public static Record? Load(string folder) => Load(folder, Read);

    // Shared for read, write and delete, so a reader never blocks Set's replacing move.
    static string Read(string path)
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadToEnd();
    }

    static Record? Load(string folder, Func<string, string> read)
    {
        var path = Path.Combine(folder, FileName);
        try
        {
            using var doc = JsonDocument.Parse(read(path));
            return Parse(doc.RootElement);
        }
        // Only a confirmed absence is no record; any other failure (access, sharing, a directory in its place) is off.
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return Record.Default; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return null; }
    }

    // The one strict reading of a v1 record, for the file and for a peer's push alike.
    static Record? Parse(JsonElement r) =>
        r.ValueKind == JsonValueKind.Object && r.TryGetProperty("v", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n == 1
            && r.TryGetProperty("version", out var ver) && ver.ValueKind == JsonValueKind.Number && ver.TryGetInt64(out var version) && version is > 0 and <= MaxVersion
            && Switch(r, "messaging") is { } messaging && Switch(r, "relay") is { } relay
            && r.TryGetProperty("setAt", out var at) && at.ValueKind == JsonValueKind.String && at.TryGetDateTimeOffset(out var setAt)
            && r.TryGetProperty("origin", out var o) && o.ValueKind == JsonValueKind.String && o.GetString() is { } from && Wire.IsDeviceId(from)
            ? new Record(version, messaging, relay, setAt, from) : null;

    static bool? Switch(JsonElement r, string name) =>
        r.TryGetProperty(name, out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() switch { "on" => true, "off" => false, _ => null } : null;

    // The read, its absence rule, the seen mark and the watermark are one step under the gate, so no other read or Set lands between.
    Record? Current()
    {
        lock (gate)
        {
            var r = Load(folder, read);
            Loaded?.Invoke();
            if (r == Record.Default) { return seen == 1 ? null : r; }
            seen = 1;
            if (r is not null) { Advance(r); }
            return r;
        }
    }

    // Only rises, whatever the order concurrent readers, sets and peers arrive in (all under the gate).
    void Advance(Record r) { if (Newer(r, observed.Version, observed.Origin)) { observed = (r.Version, r.Origin!); } }

    // Version is one above the last one read; an unreadable record does not reset it below what this host has seen. One writer at a
    // time across processes, so two sets never share a version; the record is replaced whole (temp file, then move).
    // Past MaxVersion it fails before anything is written.
    public Record Set(bool messaging, bool relay, DateTimeOffset now, string origin) => Write(() => observed.Version < MaxVersion
        ? new Record(observed.Version + 1, messaging, relay, now.ToUniversalTime(), origin)
        : throw new InvalidOperationException("the fleet flags version is exhausted; nothing was set"))!;

    // Highest version wins; at an equal version the greater origin (ordinal), so two hosts that set one version at once converge.
    static bool Newer(Record r, long version, string? origin) => r.Version > version || r.Version == version && string.CompareOrdinal(r.Origin, origin ?? "") > 0;

    // A peer's record, written as it is (never re-versioned) only when newer than the greatest this host has observed, which includes
    // its current record. It never touches LiteKill, so it cannot lift a kill.
    public bool Apply(Record record) => Write(() => Newer(record, observed.Version, observed.Origin) ? record : null) is not null;

    // The record to write, chosen after a fresh read has advanced what was observed; null writes nothing.
    Record? Write(Func<Record?> next)
    {
        var full = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        using var mutex = new Mutex(false, "AgentBridgeFleetFlags-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full)))[..16]);
        try { if (!mutex.WaitOne(TimeSpan.FromSeconds(5))) { throw new IOException("the fleet flags are being written by another process"); } }
        catch (AbandonedMutexException) { }
        try
        {
            lock (gate)
            {
                Current();
                if (next() is not { } record) { return null; }
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, FileName);
                var temp = $"{path}.{Environment.ProcessId}.tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(record.View()));
                // Another process reading the record denies the replace on Windows for a moment; retry briefly rather than fail.
                for (var attempt = 0; ; attempt++)
                {
                    try { File.Move(temp, path, overwrite: true); break; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 50) { Thread.Sleep(10); }
                }
                Advance(record);
                // Written here, so its later loss reads off even if nothing read it first.
                seen = 1;
                return record;
            }
        }
        finally { mutex.ReleaseMutex(); }
    }

    // fleet.flags.set from the person-only local path (LocalApi): both switches, each "on" or "off".
    public object Handle(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || Switch(data, "messaging") is not { } messaging || Switch(data, "relay") is not { } relay)
        { throw new ArgumentException($"{SetOp} needs messaging and relay, each \"on\" or \"off\""); }
        return Set(messaging, relay, time.GetUtcNow(), origin).View();
    }

    // agent.fleet.flags from a peer, through SessionService after the trusted-peer role check: only a present same-account host (LiteKill's
    // rule). Answers this host's record after, which the pusher takes as its acknowledgement. Received records are not forwarded as such:
    // each host pushes its own current record, so a record spreads hop by hop and a host that reconnects is told by any peer that has it.
    public object HandlePeer(LiteChannel from, JsonElement data)
    {
        if (from.Untrusted is { } why)
        {
            Log?.Invoke($"fleet flags: ignored {PeerOp} from {from.PeerId[..Math.Min(8, from.PeerId.Length)]} ({why})");
            return new { applied = false };
        }
        if (Parse(data) is not { } record) { throw new ArgumentException($"{PeerOp} needs a v1 fleet flags record"); }
        var applied = Apply(record);
        var now = Snapshot();
        return new { applied, version = now?.Version ?? 0, origin = now?.Origin };
    }

    // On the host's short tick: the current valid record to every present host of the account that has not acknowledged it.
    public Task PushAsync(RelayClient relay, ChannelHub hub, CancellationToken ct = default) =>
        PushAsync(relay.Snapshot.Presence.Where(p => p.Kind == UsagePeers.HostKind && p.Id != relay.DeviceId).Select(p => p.Id).ToArray(), async (peer, record, token) =>
        {
            SecureChannel? ch = null;
            try
            {
                ch = await hub.OpenAsync(peer, TimeSpan.FromSeconds(10));
                if (LiteChannel.Of(ch).Untrusted is not null) { return false; }
                var answer = await ch.RequestAsync(PeerOp, record.View(), TimeSpan.FromSeconds(10), token);
                return answer.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True && answer.TryGetProperty("result", out var r)
                    && r.ValueKind == JsonValueKind.Object && r.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var version)
                    && r.TryGetProperty("origin", out var o) && o.ValueKind == JsonValueKind.String && !Newer(record, version, o.GetString());
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception e) { Log?.Invoke($"fleet flags: could not tell {peer[..Math.Min(8, peer.Length)]} ({e.GetType().Name})"); return false; }
            finally { if (ch is not null) { try { await hub.CloseAsync(ch); } catch (Exception) { } } }
        }, ct);

    internal async Task PushAsync(IReadOnlyCollection<string> peers, Func<string, Record, CancellationToken, Task<bool>> tell, CancellationToken ct = default)
    {
        await pushGate.WaitAsync(ct);
        try
        {
            var present = peers.ToHashSet(StringComparer.Ordinal);
            foreach (var gone in told.Keys.Where(p => !present.Contains(p)).ToArray()) { told.Remove(gone); }
            if (Snapshot() is not { Version: > 0 } record) { return; }
            foreach (var peer in present)
            {
                ct.ThrowIfCancellationRequested();
                if (told.GetValueOrDefault(peer) != record && await tell(peer, record, ct)) { told[peer] = record; }
            }
        }
        finally { pushGate.Release(); }
    }
}

// The lite mode every messaging gate reads: the kill (dominant) and the fleet messaging flag. RelayOn adds the relay-transport flag
// for a send that leaves this host. Kills, epochs and turning off stay LiteKill's.
public sealed class FleetMode(ILiteMode kill, FleetFlags flags) : ILiteMode
{
    public bool On => kill.On && flags.MessagingOn;
    // Messaging and relay come from ONE record, so a set replacing it between two reads cannot pass a send neither allowed.
    public bool RelayOn => kill.On && flags.Snapshot() is { Messaging: true, Relay: true };
    public long KillEpoch => kill.KillEpoch;
    public void TurnOff(string why) => kill.TurnOff(why);
    public void RaiseEpoch(long epoch) => kill.RaiseEpoch(epoch);
}

// One periodic push loop per kind, so a slow peer of one (fleet flags) never delays the other (a kill). Each push finishes before the
// next tick; a failure is reported and the loop goes on until the relay ends or the host stops.
public static class PushLoop
{
    public static async Task RunAsync(TimeSpan period, Func<CancellationToken, Task> push, Func<bool> stopped, Action<Exception> failed, CancellationToken ct)
    {
        using var tick = new PeriodicTimer(period);
        try
        {
            while (!stopped() && await tick.WaitForNextTickAsync(ct))
            {
                try { await push(ct); }
                catch (Exception e) when (e is not OperationCanceledException) { failed(e); }
            }
        }
        catch (OperationCanceledException) { }
    }
}
