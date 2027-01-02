using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Local.Updates;

// #8403 (epic #8397): a host's own account of its start, which IHostProcesses.ReadProof reads: host.proof on the pipe,
// and <root>\host-proof.<profile>.json for a supervisor that cannot reach the pipe. Reshapes #7279 (SwitchHealthReport),
// whose report was written only by a slot host that found a switch baseline (so a start without one said nothing, and
// nothing read as failure), needed the relay connected (so a machine with no network would fail every proof and be sent
// back for ever), and was keyed to a transaction nothing writes.
//
// Said on EVERY start, and keyed to what runs: Version, Folder (the payload folder as a record would name it), Profile
// and the process (Pid and Started, as HostSeen has them: a file an earlier host left is not this one's proof).
// Required to be serving: PipeAnswered, StoresOpen, Reattached.
// Reported and never required: Relay; Sessions and Keepers (counts); Unresolved (what is not back yet, by name); Final
// (this report will not change again). The hand-over's cut typed sends (#8508) join it in their own slice; a reader from
// before then ignores them, as it ignores every member it does not know.
public sealed record HostProof(string Version, string? Folder, string Profile, int Pid, long Started, DateTimeOffset At, bool Final,
    bool PipeAnswered, bool StoresOpen, bool Reattached, RelayState Relay, int Sessions, int Keepers, IReadOnlyList<string> Unresolved)
{
    public const int MostUnresolved = 32;

    public Proof ToProof() => new(PipeAnswered, StoresOpen, Reattached, Relay == RelayState.Connected, Unresolved);

    // Whether this is the running host's own report, however it arrived: one that names no process is no one's.
    public bool Names(HostSeen host) => Pid > 0 && Pid == host.Pid && HostStart.Same(Started, host.Started);
}

// A process's start as HostProof.Started and HostSeen.Started hold it, defined here once: the UTC DateTime ticks of
// Process.StartTime. Both sides read the same kernel creation time, so they must be equal to the tick, as the app's
// own update checks (HostManager, UpdateObserver) compare them: any slack would let a reused pid started inside it
// take an earlier host's proof (#10779 review).
public static class HostStart
{
    public static long Of(DateTime start) => start.ToUniversalTime().Ticks;

    // Zero or less is no start at all (a host that has not read its own yet), and never matches.
    public static bool Same(long a, long b) => a > 0 && a == b;
}

public static partial class InstallStateFile
{
    // A running payload folder as a record names one: "current", or "slots/<name>". Only the path is read.
    public static string? FolderOf(string payload) => UpdateOwner.RootOf(payload) is { } root
        ? Path.GetRelativePath(root, Path.TrimEndingDirectorySeparator(Path.GetFullPath(payload))).Replace('\\', '/') : null;

    // Beside the record, one per profile (each profile has its own host).
    public static string? ProofPath(string root, string profile) => ProfilePath(root, "host-proof", profile);

    // The profile's measured switch (#8398, SwitchRecord), held to the same names and root as its proof.
    public static string? SwitchPath(string root, string profile) => ProfilePath(root, "host-switch", profile);

    // A per-profile file beside the record: <root>\<kind>.<profile><suffix>.json, the suffix (".host", say) naming a
    // second file of the same profile. Null for a name no profile folder may have, and
    // for a root that is not a whole path: a relative one would land wherever this process happens to run.
    // A profile name may hold dots, so "x.history" would name x's file with a ".history" suffix (#10807). Its dots are
    // written as '~', which no profile name holds: the profile's part of a name never has a dot, so a suffix after it
    // never reads as part of another profile's name. Every per-profile file, and any kept beside one, is named here.
    public static string? ProfilePath(string root, string kind, string profile, string suffix = "")
    {
        try { return ProfileFolders.IsValidProfile(profile) && Path.IsPathFullyQualified(root) ? Path.Combine(Path.GetFullPath(root), $"{kind}.{profile.Replace('.', '~')}{suffix}.json") : null; }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    // The host's write: whole or not at all, and replaced each time, so it holds one start and never grows. False when
    // it was not written; nothing is thrown, because nothing the host does may depend on this file.
    public static bool WriteProof(string root, HostProof proof)
    {
        byte[] bytes;
        // Capped as a read caps it, so entries a reader would discard cannot push a serving host past Limit.
        try { bytes = JsonSerializer.SerializeToUtf8Bytes(proof with { Unresolved = [.. proof.Unresolved.Take(HostProof.MostUnresolved)] }, ProtocolJson.Options); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException) { return false; }
        return ProofPath(root, proof.Profile) is { } path && bytes.Length <= Limit && Replace(path, bytes);
    }

    // Whole or not at all: the bytes go to a new file of their own name beside the path, then one rename over it, so a
    // reader sees the old file or the new one. False when it was not replaced; never throws.
    internal static bool Replace(string path, byte[] bytes)
    {
        string? staging = null;
        try
        {
            if (Linked(path)) { return false; }
            // A name of its own, made new: nothing left at a predictable name (a link, say) can redirect the write, and
            // two writes at once never share one.
            staging = $"{path}.{Guid.NewGuid():N}.tmp";
            using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { file.Write(bytes); }
            File.Move(staging, path, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { return false; }
        finally
        {
            try { if (staging is not null) { File.Delete(staging); } }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // The supervisor's read: what the host it names last said, or null when that cannot be read. Never throws. A file
    // another process wrote (an earlier host of the profile, which may well have been serving) is not this host's proof
    // and reads as null, as does one that names no process. Members this release does not know are ignored, and one
    // that is missing reads as "not yet", never as serving.
    public static HostProof? ReadProof(string root, HostSeen host)
    {
        try
        {
            if (ProofPath(root, host.Profile) is not { } path || Bytes(path, Limit, out _) is not { } bytes
                || JsonSerializer.Deserialize<HostProof>(bytes, ProtocolJson.Options) is not { } read || !read.Names(host)) { return null; }
            return read with { Unresolved = [.. (read.Unresolved ?? []).OfType<string>().Take(HostProof.MostUnresolved)] };
        }
        // A timestamp the converter cannot parse throws Format, Argument or InvalidOperation, not Json.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or FormatException or ArgumentException
            or InvalidOperationException or NotSupportedException or System.Security.SecurityException) { return null; }
    }
}
