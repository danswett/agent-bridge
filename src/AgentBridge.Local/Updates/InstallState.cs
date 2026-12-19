using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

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

    // Exactly <folder>/<name> under the root; anything that could leave it, and current\, is not a version folder.
    public bool Valid => Version is not null && Folder is not null && PackageSha256 is not null
        && VersionShape.IsMatch(Version) && Sha256Shape.IsMatch(PackageSha256)
        && Folder.Split('/') is [var parent, var name] && SafeName(parent) && SafeName(name);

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
        var core = coreA.CompareTo(coreB);
        if (core != 0) { return core; }
        return preA.Length == 0 || preB.Length == 0 ? (preA.Length == 0 ? 1 : 0) - (preB.Length == 0 ? 1 : 0) : Math.Sign(string.CompareOrdinal(preA, preB));
    }

    static (Version Core, string Pre) Parts(string version)
    {
        var dash = version.IndexOf('-');
        return (System.Version.TryParse(dash < 0 ? version : version[..dash], out var core) ? core : new Version(0, 0), dash < 0 ? "" : version[(dash + 1)..]);
    }
}

// How often a release failed its proof on this machine, and when it last did. The time is what lets the fact expire.
public sealed record FailedProof(string Version, int Count, DateTimeOffset LastAt);

public sealed record InstallState(VersionRef Current, VersionRef? Previous, VersionRef? Pending, long Generation, IReadOnlyList<FailedProof> FailedProofs)
{
    // A release that failed its proof this many times is not switched to again by itself...
    public const int FailedProofLimit = 3;
    // ...for this long after the last failure, so a good release that failed on a slow day is not refused for good (#7372).
    public static readonly TimeSpan FailedProofExpiry = TimeSpan.FromHours(24);

    public InstallState(VersionRef current, VersionRef? previous = null, VersionRef? pending = null) : this(current, previous, pending, 0, []) { }

    // Failures that still count now. A future time is no evidence (a clock set back), nor is one past the expiry.
    public int FailedProofsOf(string version, DateTimeOffset now) => Live(version, now)?.Count ?? 0;

    // Until when the release is not switched to again; null while it may be.
    public DateTimeOffset? HeldUntil(string version, DateTimeOffset now) =>
        Live(version, now) is { Count: >= FailedProofLimit } proof ? proof.LastAt + FailedProofExpiry : null;

    FailedProof? Live(string version, DateTimeOffset now) =>
        FailedProofs.FirstOrDefault(p => p.Version == version && p.LastAt <= now && now - p.LastAt < FailedProofExpiry);

    // One more failed proof of the release. Expired counts are dropped here, so the list cannot grow with history.
    public InstallState WithFailedProof(string version, DateTimeOffset now) => this with
    {
        FailedProofs = [.. FailedProofs.Where(p => p.Version != version && Live(p.Version, now) is not null),
            new(version, FailedProofsOf(version, now) + 1, now)],
    };

    // The release goes on trial, the other way a hold ends: counts against older releases leave the record now, as an
    // event, not read off the folders (which left an older release unheld while a newer folder stayed).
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
    const int MostFailedProofs = 32;

    // Never throws. Members this release does not know are ignored; a record that cannot be used says why.
    public static StateResult Read(string root)
    {
        try
        {
            var bytes = Bytes(Path.Combine(root, FileName), Limit, out var why);
            if (bytes is null) { return new(why is null ? StateRead.Missing : StateRead.Damaged, null, why); }
            using var document = JsonDocument.Parse(bytes, new() { MaxDepth = 16 });
            var json = document.RootElement;
            if (json.ValueKind != JsonValueKind.Object) { return Damaged("the record is not an object"); }
            if (!Reference(json, "Current", out var current) || current is null) { return Damaged("the record names no usable current version"); }
            if (!Reference(json, "Previous", out var previous)) { return Damaged("the record's previous version cannot be used"); }
            if (!Reference(json, "Pending", out var pending)) { return Damaged("the record's pending version cannot be used"); }
            if (Number(json, "Generation") is not { } generation || generation <= 0) { return Damaged("the record has no generation"); }
            return new(StateRead.Ok, new(current, previous, pending, generation, FailedProofs(json)), null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException
            or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
        { return Damaged($"the record cannot be read ({e.GetType().Name})"); }
    }

    static StateResult Damaged(string why) => new(StateRead.Damaged, null, why);

    // False only when the member is there and unusable; absent or null is "none".
    static bool Reference(JsonElement json, string name, out VersionRef? reference)
    {
        reference = null;
        if (!json.TryGetProperty(name, out var member) || member.ValueKind == JsonValueKind.Null) { return true; }
        if (member.ValueKind != JsonValueKind.Object) { return false; }
        var read = new VersionRef(Text(member, "Version")!, Text(member, "Folder")!, Text(member, "PackageSha256")!);
        if (!read.Valid) { return false; }
        reference = read;
        return true;
    }

    static string? Text(JsonElement json, string name) =>
        json.TryGetProperty(name, out var member) && member.ValueKind == JsonValueKind.String ? member.GetString() : null;

    static long? Number(JsonElement json, string name) =>
        json.TryGetProperty(name, out var member) && member.ValueKind == JsonValueKind.Number && member.TryGetInt64(out var number) ? number : null;

    // Lost or damaged history counts zero: nothing left behind may hold a release back (#7372).
    static FailedProof[] FailedProofs(JsonElement json)
    {
        if (!json.TryGetProperty("FailedProofs", out var list) || list.ValueKind != JsonValueKind.Array) { return []; }
        var read = new List<FailedProof>();
        foreach (var item in list.EnumerateArray().Take(MostFailedProofs))
        {
            if (item.ValueKind == JsonValueKind.Object && Text(item, "Version") is { Length: > 0 } version
                && Number(item, "Count") is > 0 and <= int.MaxValue and var times
                && item.TryGetProperty("LastAt", out var at) && at.ValueKind == JsonValueKind.String && at.TryGetDateTimeOffset(out var last)
                && read.All(p => p.Version != version))
            { read.Add(new(version, (int)times, last)); }
        }
        return [.. read];
    }

    // The file's bytes; null with no reason when it is not there, null with a reason when it cannot be used.
    static byte[]? Bytes(string path, int limit, out string? why)
    {
        why = null;
        if (Linked(path)) { why = "a link is in its path"; return null; }
        FileStream file;
        try { file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        using (file)
        {
            if (file.Length is <= 0 || file.Length > limit) { why = $"its size ({file.Length} bytes) is outside 1 to {limit}"; return null; }
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            return bytes;
        }
    }

    // A link where the file should be would have it read or written elsewhere. Only the path itself is looked at: above
    // the root is the person's own arrangement (a redirected profile folder, audit row 27).
    static bool Linked(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    // Writes the next record over `expected` (the record the caller read, or null for none usable). Null, with why, when
    // the disk changed or the write failed: nothing thrown, the old record whole. The generation rises by one; unknown
    // members are kept. beforeReplace runs with the new bytes durable and the old record in place (tests stop there).
    public static (InstallState? Written, string? Why) Write(string root, InstallState? expected, InstallState next, Action? beforeReplace = null)
    {
        var path = Path.Combine(root, FileName);
        var staging = Path.Combine(root, $".state-{Guid.NewGuid():N}.tmp");
        try
        {
            if (!next.Current.Valid || next.Previous is { Valid: false } || next.Pending is { Valid: false }) { return (null, "the next record names a version that cannot be used"); }
            if (Linked(path)) { return (null, "a link is in the record's path"); }
            using var writer = Lock(root);
            if (writer is null) { return (null, "another writer holds the record"); }
            var disk = Read(root);
            if (expected is null ? disk.Read == StateRead.Ok : disk.State != expected) { return (null, "the record changed since it was read"); }
            var written = next with { Generation = Math.Max(disk.State?.Generation ?? 0, next.Generation - 1) + 1 };
            var json = Kept(path);
            json["Current"] = Node(written.Current);
            json["Previous"] = Node(written.Previous);
            json["Pending"] = Node(written.Pending);
            json["Generation"] = written.Generation;
            json["FailedProofs"] = new JsonArray([.. written.FailedProofs.Select(p => (JsonNode)new JsonObject
                { ["Version"] = p.Version, ["Count"] = p.Count, ["LastAt"] = p.LastAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture) })]);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(json);
            if (bytes.Length > Limit) { return (null, "the next record is larger than a record may be"); }
            using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { file.Write(bytes); file.Flush(flushToDisk: true); }
            beforeReplace?.Invoke();
            // One rename: a reader sees the old record or the new one, and a power cut leaves one of them whole.
            File.Move(staging, path, overwrite: true);
            return (written, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or System.Security.SecurityException)
        { return (null, $"the record could not be written ({e.GetType().Name})"); }
        finally
        {
            try { File.Delete(staging); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // A handle, so a dead writer lets go by itself. Tried for a second, then the next look tries again.
    static FileStream? Lock(string root)
    {
        for (var tries = 0; ; tries++)
        {
            try { return new(Path.Combine(root, ".state.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None); }
            catch (DirectoryNotFoundException) { return null; }
            catch (IOException) when (tries < 20) { Thread.Sleep(50); }
            catch (IOException) { return null; }
        }
    }

    // What is on disk now, to carry the members this release does not know into the next record.
    static JsonObject Kept(string path)
    {
        try { return Bytes(path, Limit, out _) is { } bytes && JsonNode.Parse(bytes) is JsonObject kept ? kept : []; }
        catch (JsonException) { return []; }
    }

    static JsonNode? Node(VersionRef? reference) => reference is null ? null
        : new JsonObject { ["Version"] = reference.Version, ["Folder"] = reference.Folder, ["PackageSha256"] = reference.PackageSha256 };
}
