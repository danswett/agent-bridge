using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Local.Updates;

// #8403 (epic #8397): a host's own account of its start, which IHostProcesses.ReadProof reads: host.proof on the pipe,
// and <root>\host-proof.<profile>.json for a supervisor that cannot reach the pipe. Reshapes #7279, whose report was
// written only by a slot host that found a switch baseline (so a start without one said nothing, and nothing read as
// failure), needed the relay connected (so a machine with no network would fail every proof and be sent back for ever),
// and was keyed to a transaction nothing writes.
//
// Said on EVERY start, and keyed to what runs: Version, Folder (the payload folder as a record would name it), Profile
// and the process (Pid and Started, as HostSeen has them: a file an earlier host left is not this one's proof).
// Required to be serving: PipeAnswered, StoresOpen, Reattached.
// Reported and never required: Relay; Sessions and Keepers (counts); Unresolved (what is not back yet, by name);
// CutSends (typed messages the last host may have cut); Final (this report will not change again).
public sealed record HostProof(string Version, string? Folder, string Profile, int Pid, long Started, DateTimeOffset At, bool Final,
    bool PipeAnswered, bool StoresOpen, bool Reattached, RelayState Relay, int Sessions, int Keepers,
    IReadOnlyList<string> Unresolved, IReadOnlyList<CutSend> CutSends)
{
    public const int MostUnresolved = 32;

    public Proof ToProof() => new(PipeAnswered, StoresOpen, Reattached, Relay == RelayState.Connected, Unresolved);
}

// A process's start as HostProof.Started and HostSeen.Started hold it, defined here once: the UTC DateTime ticks of
// Process.StartTime. Two readings of one start can differ by clock rounding, so they are the same within Slack.
public static class HostStart
{
    public static readonly TimeSpan Slack = TimeSpan.FromSeconds(1);

    public static long Of(DateTime start) => start.ToUniversalTime().Ticks;

    // Zero or less is no start at all (a host that has not read its own yet), and never matches.
    public static bool Same(long a, long b) => a > 0 && b > 0 && Math.Abs(a - b) <= Slack.Ticks;
}

public static partial class InstallStateFile
{
    // A running payload folder as a record names one: "current", or "<folder>/<name>". Only the path is read.
    public static string? FolderOf(string payload) => UpdateOwner.RootOf(payload) is { } root
        ? Path.GetRelativePath(root, Path.TrimEndingDirectorySeparator(Path.GetFullPath(payload))).Replace('\\', '/') : null;

    // Beside the record, one per profile (each profile has its own host). Null for a name no profile folder may have.
    public static string? ProofPath(string root, string profile) =>
        ProfileFolders.IsValidProfile(profile) ? Path.Combine(root, $"host-proof.{profile}.json") : null;

    // The host's write: whole or not at all, and replaced each time, so it holds one start and never grows. False when
    // it was not written; nothing is thrown, because nothing the host does may depend on this file.
    public static bool WriteProof(string root, HostProof proof)
    {
        if (ProofPath(root, proof.Profile) is not { } path) { return false; }
        // A name of its own, made new: nothing left at a predictable name (a link, say) can redirect the write.
        var staging = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (Linked(path)) { return false; }
            // Capped as a read caps them, so entries a reader would discard cannot push a serving host past Limit.
            var bytes = JsonSerializer.SerializeToUtf8Bytes(proof with
            {
                Unresolved = [.. proof.Unresolved.Take(HostProof.MostUnresolved)],
                CutSends = [.. proof.CutSends.Take(HostProof.MostUnresolved)],
            }, ProtocolJson.Options);
            if (bytes.Length > Limit) { return false; }
            using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { file.Write(bytes); }
            File.Move(staging, path, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException) { return false; }
        finally
        {
            try { File.Delete(staging); }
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
                || JsonSerializer.Deserialize<HostProof>(bytes, ProtocolJson.Options) is not { } read
                || read.Pid <= 0 || read.Pid != host.Pid || !HostStart.Same(read.Started, host.Started)) { return null; }
            return read with
            {
                Unresolved = [.. (read.Unresolved ?? []).OfType<string>().Take(HostProof.MostUnresolved)],
                CutSends = [.. (read.CutSends ?? []).OfType<CutSend>().Take(HostProof.MostUnresolved)],
            };
        }
        // A timestamp the converter cannot parse throws Format, Argument or InvalidOperation, not Json.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or FormatException or ArgumentException
            or InvalidOperationException or NotSupportedException or System.Security.SecurityException) { return null; }
    }
}
