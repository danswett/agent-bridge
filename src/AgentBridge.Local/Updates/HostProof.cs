using System.Text.Json;
using AgentBridge.Protocol;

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

public static partial class InstallStateFile
{
    // A running payload folder as a record names one: "current", or "<folder>/<name>". Only the path is read.
    public static string? FolderOf(string payload) => UpdateOwner.RootOf(payload) is { } root
        ? Path.GetRelativePath(root, Path.TrimEndingDirectorySeparator(Path.GetFullPath(payload))).Replace('\\', '/') : null;

    // Beside the record, one per profile (each profile has its own host). Null for a profile that is not a plain name.
    public static string? ProofPath(string root, string profile) =>
        profile is { Length: > 0 and <= 64 } && profile.Trim('.', ' ') == profile && profile.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            ? Path.Combine(root, $"host-proof.{profile}.json") : null;

    // The host's write: whole or not at all, and replaced each time, so it holds one start and never grows. False when
    // it was not written; nothing is thrown, because nothing the host does may depend on this file.
    public static bool WriteProof(string root, HostProof proof)
    {
        if (ProofPath(root, proof.Profile) is not { } path) { return false; }
        try
        {
            if (Linked(path)) { return false; }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(proof, ProtocolJson.Options);
            if (bytes.Length > Limit) { return false; }
            File.WriteAllBytes(path + ".tmp", bytes);
            File.Move(path + ".tmp", path, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException) { return false; }
    }

    // The supervisor's read: what the profile's host last said, or null when that cannot be read. Never throws. Members
    // this release does not know are ignored, and one that is missing reads as "not yet", never as serving.
    public static HostProof? ReadProof(string root, string profile)
    {
        try
        {
            if (ProofPath(root, profile) is not { } path || Bytes(path, Limit, out _) is not { } bytes
                || JsonSerializer.Deserialize<HostProof>(bytes, ProtocolJson.Options) is not { } read) { return null; }
            return read with
            {
                Unresolved = [.. (read.Unresolved ?? []).OfType<string>().Take(HostProof.MostUnresolved)],
                CutSends = [.. (read.CutSends ?? []).OfType<CutSend>().Take(HostProof.MostUnresolved)],
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or System.Security.SecurityException) { return null; }
    }
}
