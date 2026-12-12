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
    public const string FileName = "fleet-flags.json", SetOp = "fleet.flags.set";

    public sealed record Record(long Version, bool Messaging, bool Relay, DateTimeOffset? SetAt, string? Origin)
    {
        public static readonly Record Default = new(0, true, true, null, null);
        public object View() => new { v = 1, version = Version, messaging = Messaging ? "on" : "off", relay = Relay ? "on" : "off", setAt = SetAt, origin = Origin };
    }

    readonly string folder, origin;
    readonly TimeProvider time;
    readonly Func<string, string> read;
    int seen;
    long highest;
    // Held by this host's readers and its Set, so its own reads never block the replacing move and never interleave a set.
    readonly object gate = new();
    // Tests only: runs between a read and what it changes, to force interleavings.
    internal Action? Loaded { get; init; }

    public FleetFlags(string folder, string origin = "", TimeProvider? time = null, Func<string, string>? read = null)
    {
        (this.folder, this.origin, this.time, this.read) = (folder, origin, time ?? TimeProvider.System, read ?? Read);
        // One startup read: anything but a confirmed absence counts as seen (its later loss reads off), and a valid record's version
        // is the floor for the next set even if the record turns unreadable first.
        var startup = Load(folder, this.read);
        (seen, highest) = (startup == Record.Default ? 0 : 1, startup?.Version ?? 0);
    }

    public bool MessagingOn => Current()?.Messaging == true;
    public bool RelayOn => Current()?.Relay == true;
    public Record? Snapshot() => Current();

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
            var r = doc.RootElement;
            return r.ValueKind == JsonValueKind.Object && r.TryGetProperty("v", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n == 1
                && r.TryGetProperty("version", out var ver) && ver.ValueKind == JsonValueKind.Number && ver.TryGetInt64(out var version) && version > 0
                && Switch(r, "messaging") is { } messaging && Switch(r, "relay") is { } relay
                && r.TryGetProperty("setAt", out var at) && at.ValueKind == JsonValueKind.String && at.TryGetDateTimeOffset(out var setAt)
                && r.TryGetProperty("origin", out var o) && o.GetString() is { } from && Wire.IsDeviceId(from)
                ? new Record(version, messaging, relay, setAt, from) : null;
        }
        // Only a confirmed absence is no record; any other failure (access, sharing, a directory in its place) is off.
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return Record.Default; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return null; }
    }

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
            if (r is not null) { Advance(r.Version); }
            return r;
        }
    }

    // The watermark only rises, whatever the order concurrent readers and Set arrive in.
    void Advance(long version)
    {
        for (long cur; (cur = Interlocked.Read(ref highest)) < version && Interlocked.CompareExchange(ref highest, version, cur) != cur;) { }
    }

    // Version is one above the last one read; an unreadable record does not reset it below what this host has seen. One writer at a
    // time across processes, so two sets never share a version; the record is replaced whole (temp file, then move).
    public Record Set(bool messaging, bool relay, DateTimeOffset now, string origin)
    {
        var full = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        using var mutex = new Mutex(false, "AgentBridgeFleetFlags-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full)))[..16]);
        try { if (!mutex.WaitOne(TimeSpan.FromSeconds(5))) { throw new IOException("the fleet flags are being written by another process"); } }
        catch (AbandonedMutexException) { }
        try
        {
            lock (gate)
            {
                var record = new Record(Math.Max(Current()?.Version ?? 0, Interlocked.Read(ref highest)) + 1, messaging, relay, now.ToUniversalTime(), origin);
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
                Advance(record.Version);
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
