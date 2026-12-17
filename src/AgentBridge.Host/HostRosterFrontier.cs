using System.Text.Json;
using System.Text.Unicode;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Roster;
using AgentBridge.Transport;

namespace AgentBridge.Host;

public sealed partial class HostRosterReader
{
    // Include capped non-removals, admitted evidence, and every possible signer's removal budget.
    internal const int MaxFrontierHeads = RosterVerifier.MaxEntries + RosterVerifier.EvidenceTotal +
        (RosterVerifier.MaxAdds + RosterVerifier.EvidenceTotal) * RosterVerifier.SignerBudget;
    internal const int MaxFrontierEntries = MaxFrontierHeads + 2 * RosterVerifier.EvidenceTotal;
    internal const int MaxFrontierBytes = 4096 + (MaxFrontierHeads + MaxFrontierEntries) * 46;
    sealed record Frontier(int V, string Account, string Generation, string Genesis, string[] Heads, string[] Order);
    byte[][] acceptedFrontier = [];
    string FrontierPath => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(pinPath))!, "roster-frontier.json");
    internal Action? BeforeFrontierCommit { get; set; }

    string? CommitFrontier(RelayRoster relay, out (RosterCheck Check, RosterVerifier? Verifier) result)
    {
        result = default;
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
                foreach (var h in value.Order) { Codec.FromBase64Url(h ?? throw new InvalidDataException(), 32, "entry"); }
                if (value.V != 1 || hashes.Length is < 1 or > MaxFrontierHeads || value.Order.Length is < 1 or > MaxFrontierEntries ||
                    value.Order.Distinct(StringComparer.Ordinal).Count() != value.Order.Length ||
                    hashes.Zip(hashes.Skip(1), (a, b) => Ids.HeadOrder.Compare(a, b) >= 0).Any(b => b))
                { throw new InvalidDataException(); }
                return value;
            });
            if (issue is not null) { return issue; }
            if (stored is null && acceptedFrontier.Length != 0) { return "pin-unreadable"; }
            var identity = pin!;
            if (stored is not null && (stored.Account != identity.Account || stored.Generation != identity.Generation ||
                stored.Genesis != Codec.Base64Url(identity.Genesis))) { return "pin-mismatch"; }
            result = HostRoster.Read(relay, identity.Account, clock, new RosterVerifier(identity.Account, identity.Generation, clock), stored?.Order);
            if (result.Verifier is not { } candidate || candidate.Graph.Count == 0 ||
                !candidate.Graph[0].Hash.AsSpan().SequenceEqual(identity.Genesis)) { return "pin-mismatch"; }
            var order = candidate.Graph.Nodes.Where(n => candidate.Holds(n.Hash)).Select(n => Codec.Base64Url(n.Hash)).ToArray();
            if (stored is not null && !order.Take(stored.Order.Length).SequenceEqual(stored.Order)) { return "head-regress"; }
            var heads = stored?.Heads.Select(h => Codec.FromBase64Url(h, 32, "head")).ToArray() ?? [];
            var next = candidate.Heads.ToArray();
            var exact = next.Select(h => Codec.Base64Url(h)).ToHashSet(StringComparer.Ordinal);
            var storedExact = stored?.Heads.ToHashSet(StringComparer.Ordinal) ?? [];
            bool Covered(byte[] h) => exact.Contains(Codec.Base64Url(h)) || Descends(candidate, h, next);
            if (identity.Heads.Concat(Verified?.Heads ?? []).Concat(heads).Any(h => !Covered(h)) ||
                acceptedFrontier.Any(h => !storedExact.Contains(Codec.Base64Url(h)) && !Descends(candidate, h, heads))) { return "head-regress"; }
            if (next.Length is < 1 or > MaxFrontierHeads || order.Length > MaxFrontierEntries) { return "frontier-store"; }
            var value = new Frontier(1, identity.Account, identity.Generation, Codec.Base64Url(identity.Genesis),
                [.. next.Select(h => Codec.Base64Url(h))], order);
            if (stored is null || !stored.Heads.SequenceEqual(value.Heads) || !stored.Order.SequenceEqual(order))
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
