using System.Text.Json;
using System.Text.Unicode;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Roster;

namespace AgentBridge.Host;

public sealed partial class HostRosterReader
{
    // Include capped non-removals, admitted evidence, and every possible signer's removal budget.
    internal const int MaxFrontierHeads = RosterVerifier.MaxEntries + RosterVerifier.EvidenceTotal +
        (RosterVerifier.MaxAdds + RosterVerifier.EvidenceTotal) * RosterVerifier.SignerBudget;
    internal const int MaxFrontierBytes = 4096 + MaxFrontierHeads * 46; // Full base64url hashes plus JSON and identity.
    sealed record Frontier(int V, string Account, string Generation, string Genesis, string[] Heads);
    byte[][] acceptedFrontier = [];
    string FrontierPath => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(pinPath))!, "roster-frontier.json");
    internal Action? BeforeFrontierCommit { get; set; }

    string? CommitFrontier(RosterVerifier candidate)
    {
        string? temporary = null;
        try
        {
            var lockPath = FrontierPath + ".lock";
            if (ReadPrivate(lockPath, 0, bytes => bytes).Problem is not null) { return "frontier-store"; }
            var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) { options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; }
            using var lease = new FileStream(lockPath, options);
            var (stored, issue) = ReadPrivate(FrontierPath, MaxFrontierBytes, bytes =>
            {
                if (!Utf8.IsValid(bytes)) { throw new InvalidDataException(); }
                var value = JsonSerializer.Deserialize<Frontier>(bytes, TransitionJson) ?? throw new InvalidDataException();
                var hashes = value.Heads.Select(h => Codec.FromBase64Url(h ?? throw new InvalidDataException(), 32, "head")).ToArray();
                if (value.V != 1 || hashes.Length is < 1 or > MaxFrontierHeads ||
                    hashes.Zip(hashes.Skip(1), (a, b) => Ids.HeadOrder.Compare(a, b) >= 0).Any(b => b))
                { throw new InvalidDataException(); }
                return value;
            });
            if (issue is not null) { return issue; }
            if (stored is null && acceptedFrontier.Length != 0) { return "pin-unreadable"; }
            var identity = pin!;
            if (stored is not null && (stored.Account != identity.Account || stored.Generation != identity.Generation ||
                stored.Genesis != Codec.Base64Url(identity.Genesis))) { return "pin-mismatch"; }
            var heads = stored?.Heads.Select(h => Codec.FromBase64Url(h, 32, "head")).ToArray() ?? [];
            if (heads.Any(h => !Descends(candidate, h)) ||
                acceptedFrontier.Any(h => !Descends(candidate, h, heads))) { return "head-regress"; }
            var next = candidate.Heads.ToArray();
            if (next.Length is < 1 or > MaxFrontierHeads) { return "frontier-store"; }
            var value = new Frontier(1, identity.Account, identity.Generation, Codec.Base64Url(identity.Genesis),
                [.. next.Select(h => Codec.Base64Url(h))]);
            if (stored is null || !stored.Heads.SequenceEqual(value.Heads))
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(value, TransitionJson);
                if (bytes.Length > MaxFrontierBytes) { return "frontier-store"; }
                temporary = FrontierPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using (var stream = PrivateFolder.CreateNew(temporary)) { stream.Write(bytes); stream.Flush(flushToDisk: true); }
                BeforeFrontierCommit?.Invoke();
                File.Move(temporary, FrontierPath, overwrite: true);
            }
            acceptedFrontier = next;
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return "frontier-store";
        }
        // A cleanup failure must not mask the persistence result.
        finally
        {
            try { if (temporary is not null) { File.Delete(temporary); } }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
