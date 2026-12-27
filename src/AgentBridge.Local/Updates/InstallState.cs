using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AgentBridge.Local.Updates;

// #8400, #8402 (epic #8397): the one record of what an installation runs. Nothing in the product reads or writes it yet.
//
// It is a NEW file (state.json) beside active-slot.json, not new members on that file: SlotPointer and every root
// launcher already on a machine reject a pointer with a member they do not know and then start current\, a silent
// downgrade (audit rows 18 and 24). So this reader is the opposite: what it does not know it ignores, and what it
// cannot read is "damaged", which is a fact to rebuild from and never an exception.

// One version folder of the installation: slots\<version>-<sha256 of its package>, relative to the root, '/' between.
public sealed record VersionRef(string Version, string Folder, string PackageSha256)
{
    static readonly Regex VersionShape = new(@"\A[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?\z", RegexOptions.CultureInvariant);
    static readonly Regex Sha256Shape = new(@"\A[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant);

    // A folder is exactly slots/<version>-<sha256> under the root, naming this version and package: nothing else, so
    // nothing that could leave the root and not current\ (which no record ever names), is a version folder.
    public bool Valid => Version is not null && Folder is not null && PackageSha256 is not null
        && VersionShape.IsMatch(Version) && Sha256Shape.IsMatch(PackageSha256)
        && Folder.Split('/') is ["slots", var name] && SafeName(name) && name == Version + "-" + PackageSha256;

    static bool SafeName(string name) => name.Length is > 0 and <= 200 && name is not ("." or "..") && name.Trim() == name
        && name.IndexOfAny([.. Path.GetInvalidFileNameChars(), ':', '\\', '/']) < 0;

    // slots\<version>-<sha256> names both; null for any other folder name.
    public static VersionRef? FromFolderName(string name)
    {
        var dash = name.LastIndexOf('-');
        if (dash <= 0) { return null; }
        var named = new VersionRef(name[..dash], "slots/" + name, name[(dash + 1)..]);
        return named.Valid ? named : null;
    }

    // Release order: numbers by value, and a release above its own pre-releases.
    public static int Order(string a, string b)
    {
        var (coreA, preA) = Parts(a);
        var (coreB, preB) = Parts(b);
        var core = coreA.Zip(coreB, (x, y) => x.CompareTo(y)).FirstOrDefault(c => c != 0);
        if (core != 0) { return core; }
        if (preA.Length == 0 || preB.Length == 0) { return (preA.Length == 0 ? 1 : 0) - (preB.Length == 0 ? 1 : 0); }
        // SemVer: identifier by identifier, numbers by value and below words, fewer identifiers first (beta.10 > beta.2).
        string[] idsA = preA.Split('.'), idsB = preB.Split('.');
        for (var i = 0; i < Math.Min(idsA.Length, idsB.Length); i++)
        {
            var numA = ulong.TryParse(idsA[i], out var x);
            var numB = ulong.TryParse(idsB[i], out var y);
            var id = numA && numB ? x.CompareTo(y) : numA != numB ? (numA ? -1 : 1) : string.CompareOrdinal(idsA[i], idsB[i]);
            if (id != 0) { return Math.Sign(id); }
        }
        return idsA.Length.CompareTo(idsB.Length);
    }

    // Major, minor and patch by value at any size: System.Version read a number above int32 as no version (0.0), and
    // put 9999999999.0.0 below 0.1.0. What is not a version (a damaged count's name) orders as 0.0.0.
    static (System.Numerics.BigInteger[] Core, string Pre) Parts(string version)
    {
        var dash = version.IndexOf('-');
        var core = (dash < 0 ? version : version[..dash]).Split('.');
        System.Numerics.BigInteger[] numbers = [0, 0, 0];
        if (core.Length == 3 && core.All(n => n.Length > 0 && n.All(char.IsAsciiDigit)))
        { numbers = [.. core.Select(n => System.Numerics.BigInteger.Parse(n, System.Globalization.CultureInfo.InvariantCulture))]; }
        return (numbers, dash < 0 ? "" : version[(dash + 1)..]);
    }
}

// How often a release failed its proof on this machine, and when it last did. The time is what lets the fact expire.
public sealed record FailedProof(string Version, int Count, DateTimeOffset LastAt);

public sealed record InstallState(VersionRef Current, VersionRef? Previous, VersionRef? Pending, long Generation, IReadOnlyList<FailedProof> FailedProofs)
{
    // A release that failed its proof this many times is not switched to again by itself...
    public const int FailedProofLimit = 3;
    // ...for this long after the last failure. Without the expiry the count is a "tried, give up" record: a good
    // release that failed three times on a slow or offline day would stay refused until the next release (#7372).
    public static readonly TimeSpan FailedProofExpiry = TimeSpan.FromHours(24);

    public InstallState(VersionRef current, VersionRef? previous = null, VersionRef? pending = null) : this(current, previous, pending, 0, []) { }

    // Failures that still count at this moment. A time in the future is no evidence (a clock set back must not hold a
    // release for longer than the expiry), and neither is one past the expiry.
    public int FailedProofsOf(string version, DateTimeOffset now) => Live(version, now)?.Count ?? 0;

    // Until when the release is not switched to again; null while it may be.
    public DateTimeOffset? HeldUntil(string version, DateTimeOffset now) =>
        Live(version, now) is { Count: >= FailedProofLimit } proof ? (proof.LastAt > DateTimeOffset.MaxValue - FailedProofExpiry ? DateTimeOffset.MaxValue : proof.LastAt + FailedProofExpiry) : null;

    FailedProof? Live(string version, DateTimeOffset now) =>
        FailedProofs.FirstOrDefault(p => p.Version == version && p.LastAt <= now && now - p.LastAt < FailedProofExpiry);

    // One more failed proof of the release. Expired counts are dropped here, and only the newest the record can hold
    // are kept, so what is written is what is read back.
    public InstallState WithFailedProof(string version, DateTimeOffset now) => this with
    {
        FailedProofs = (FailedProof[])[.. FailedProofs.Where(p => p.Version != version && Live(p.Version, now) is not null),
            new(version, FailedProofsOf(version, now) is var count && count == int.MaxValue ? count : count + 1, now)] is var all && all.Length > InstallStateFile.MostFailedProofs
            ? all[^InstallStateFile.MostFailedProofs..] : all,
    };

    // The release goes on trial. This is the other way a hold ends: counts against older releases leave the
    // record now, as an event. Reading it off the folders instead ("a newer folder exists") left an older release with
    // no hold at all for as long as that folder stayed, tried and failed on every look.
    public InstallState OnTrial(VersionRef to) => this with
    {
        Pending = to, FailedProofs = [.. FailedProofs.Where(p => VersionRef.Order(p.Version, to.Version) >= 0)],
    };

    // The list is compared by content: a write is refused when the record on disk is not the one the writer read.
    public bool Equals(InstallState? other) => other is not null && Current == other.Current && Previous == other.Previous
        && Pending == other.Pending && Generation == other.Generation && FailedProofs.SequenceEqual(other.FailedProofs);
    public override int GetHashCode() => HashCode.Combine(Current, Previous, Pending, Generation, FailedProofs.Count);
}

public enum StateRead { Ok, Missing, Damaged }

public readonly record struct StateResult(StateRead Read, InstallState? State, string? Why);

public static partial class InstallStateFile
{
    public const string FileName = "state.json";
    // Far above any real record (three references and a few counts), and small enough to read on every look.
    public const int Limit = 64 * 1024;
    internal const int MostFailedProofs = 32;
}
