using System.Runtime.InteropServices;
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
    // SemVer 2.0.0: three numbers with no leading zero, then dot-separated pre-release identifiers, then build metadata.
    const string Identifier = @"(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)";
    static readonly Regex SemVer = new(@"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-(" + Identifier + @"(?:\." + Identifier
        + @")*))?(\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z", RegexOptions.CultureInvariant);
    static readonly Regex Sha256Shape = new(@"\A[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant);

    // A folder is exactly slots/<version>-<sha256>, the name preparation gives it, and nothing else: "current/x", a
    // sibling of slots or a second segment would otherwise become a folder the host's caller check trusts (#8405).
    // Version and digest hold no separator and no dot-only name, so neither can the folder.
    public bool Valid => Invalid is null;

    // Why this cannot be used; null when it can. A version that is not a SemVer version has no place in the order, so it
    // is never named and never switched to: it is not read as 0.0.0.
    public string? Invalid => Version is null || Folder is null || PackageSha256 is null ? "a member is missing"
        : SemVer.Match(Version) is not { Success: true } version ? $"'{Version}' is not a version (three numbers, then an optional pre-release)"
        : version.Groups[5].Success ? $"'{Version}' carries build metadata, which names no release"
        : !Sha256Shape.IsMatch(PackageSha256) ? "the package's SHA-256 is not 64 hex digits"
        : Folder.Length > 200 || !Folder.StartsWith("slots/", StringComparison.Ordinal)
            || !string.Equals(Folder["slots/".Length..], $"{Version}-{PackageSha256}", StringComparison.OrdinalIgnoreCase)
            ? $"the folder is not slots/{Version}-<the package's SHA-256>" : null;

    // slots\<version>-<sha256> names both; null for any other folder name.
    public static VersionRef? FromFolderName(string name)
    {
        var dash = name.LastIndexOf('-');
        if (dash <= 0) { return null; }
        var named = new VersionRef(name[..dash], "slots/" + name, name[(dash + 1)..]);
        return named.Valid ? named : null;
    }

    // SemVer 2.0.0 precedence: the three numbers by value; a release above its own pre-releases; pre-release
    // identifiers left to right, numbers by value and below words, words in ASCII order, and the longer list above its
    // own beginning; build metadata ignored. Numbers are compared as digits, so none is too large. Null when either is
    // not a version: there is then no order, and every caller treats that as "not newer".
    public static int? Order(string? a, string? b)
    {
        if (a is null || b is null || SemVer.Match(a) is not { Success: true } x || SemVer.Match(b) is not { Success: true } y) { return null; }
        for (var part = 1; part <= 3; part++)
        {
            if (Number(x.Groups[part].Value, y.Groups[part].Value) is not 0 and var core) { return core; }
        }
        if (!x.Groups[4].Success || !y.Groups[4].Success) { return (x.Groups[4].Success ? 0 : 1) - (y.Groups[4].Success ? 0 : 1); }
        var (left, right) = (x.Groups[4].Value.Split('.'), y.Groups[4].Value.Split('.'));
        for (var i = 0; i < Math.Min(left.Length, right.Length); i++)
        {
            var (number, other) = (left[i].All(char.IsAsciiDigit), right[i].All(char.IsAsciiDigit));
            var order = number && other ? Number(left[i], right[i]) : number != other ? (number ? -1 : 1) : Math.Sign(string.CompareOrdinal(left[i], right[i]));
            if (order != 0) { return order; }
        }
        return left.Length.CompareTo(right.Length);
    }

    // Two numbers written without leading zeros: the longer is the larger.
    static int Number(string a, string b) => a.Length != b.Length ? a.Length.CompareTo(b.Length) : Math.Sign(string.CompareOrdinal(a, b));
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
        Live(version, now) is { Count: >= FailedProofLimit } proof ? proof.LastAt + FailedProofExpiry : null;

    FailedProof? Live(string version, DateTimeOffset now) =>
        FailedProofs.FirstOrDefault(p => p.Version == version && p.LastAt <= now && now - p.LastAt < FailedProofExpiry);

    // One more failed proof of the release. Expired counts are dropped here, so the list cannot grow with history.
    public InstallState WithFailedProof(string version, DateTimeOffset now) => this with
    {
        FailedProofs = [.. FailedProofs.Where(p => p.Version != version && Live(p.Version, now) is not null),
            new(version, FailedProofsOf(version, now) + 1, now)],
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
    const int MostFailedProofs = 32;

    // Never throws. Members this release does not know are ignored; a record that cannot be used says why.
    public static StateResult Read(string root)
    {
        try
        {
            if (SlotsLinked(root)) { return Damaged(SlotsAreLinked); }
            var bytes = Bytes(Path.Combine(root, FileName), Limit, out var why);
            if (bytes is null) { return new(why is null ? StateRead.Missing : StateRead.Damaged, null, why); }
            using var document = JsonDocument.Parse(bytes, new() { MaxDepth = 16 });
            var json = document.RootElement;
            if (json.ValueKind != JsonValueKind.Object) { return Damaged("the record is not an object"); }
            if (!Reference(json, "Current", out var current, out var bad) || current is null) { return Damaged($"the record names no usable current version: {bad ?? "none is named"}"); }
            if (!Reference(json, "Previous", out var previous, out bad)) { return Damaged($"the record's previous version cannot be used: {bad}"); }
            if (!Reference(json, "Pending", out var pending, out bad)) { return Damaged($"the record's pending version cannot be used: {bad}"); }
            if (Number(json, "Generation") is not { } generation || generation <= 0) { return Damaged("the record has no generation"); }
            return new(StateRead.Ok, new(current, previous, pending, generation, FailedProofs(json)), null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException
            or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
        { return Damaged($"the record cannot be read ({e.GetType().Name})"); }
    }

    static StateResult Damaged(string why) => new(StateRead.Damaged, null, why);

    // slots\ standing as a junction or a symbolic link puts every version folder somewhere else: no record, pointer or
    // folder under it is then believed, by Read, Adopt or NamedFolders alike.
    public const string SlotsAreLinked = "the slots folder is a link, so no version folder under it is named";
    static bool SlotsLinked(string root) => Linked(Path.Combine(root, "slots"));

    // False only when the member is there and unusable; absent or null is "none".
    static bool Reference(JsonElement json, string name, out VersionRef? reference, out string? why)
    {
        (reference, why) = (null, null);
        if (!json.TryGetProperty(name, out var member) || member.ValueKind == JsonValueKind.Null) { return true; }
        if (member.ValueKind != JsonValueKind.Object) { why = "it is not an object"; return false; }
        var read = new VersionRef(Text(member, "Version")!, Text(member, "Folder")!, Text(member, "PackageSha256")!);
        if ((why = read.Invalid) is not null) { return false; }
        reference = read;
        return true;
    }

    internal static string? Text(JsonElement json, string name) =>
        json.TryGetProperty(name, out var member) && member.ValueKind == JsonValueKind.String ? member.GetString() : null;

    internal static long? Number(JsonElement json, string name) =>
        json.TryGetProperty(name, out var member) && member.ValueKind == JsonValueKind.Number && member.TryGetInt64(out var number) ? number : null;

    // Lost or damaged history counts zero: nothing left behind may hold a release back (#7372 counted it as a failure
    // of every release).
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
    internal static byte[]? Bytes(string path, int limit, out string? why)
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

    // A link standing where the file should be would have it read from, or written to, somewhere else. Only the path
    // itself is looked at. SlotLayout and SlotPointer refuse a link anywhere above it as well, and an installation under
    // a redirected profile folder is then refused for ever (audit row 27); what is above the root is the person's own
    // arrangement, and a record that could never be read there could never be rebuilt either.
    internal static bool Linked(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    // Writes the next record over the one the caller read: `expected` is that record, or null when the caller found
    // none it could use. Written is null, with the reason, when the record on disk is no longer that one or the write
    // failed; nothing is thrown and the old record is whole, so the caller looks again. The generation rises by one.
    // Members this release does not know are kept. `at` is told each point a power cut could fall at (tests take the
    // disk there): "staging" before the new bytes, "staged" with them durable beside the old record, "marked" with the
    // generation kept in the lock too, "replaced" after the one rename. Whichever it falls at, the record still loads,
    // the generation never goes back, and the next write tries to clear what a cut left. A staged file it cannot delete (one
    // held open by a scanner, say) is only clutter: it is never read, and the write goes ahead rather than every later write
    // failing on it until a person clears it (#8828 review).
    public static (InstallState? Written, string? Why) Write(string root, InstallState? expected, InstallState next, Action<string>? at = null)
    {
        var path = Path.Combine(root, FileName);
        var staging = Path.Combine(root, $".state-{Guid.NewGuid():N}.tmp");
        try
        {
            if ((next.Current.Invalid ?? next.Previous?.Invalid ?? next.Pending?.Invalid) is { } bad) { return (null, $"the next record names a version that cannot be used: {bad}"); }
            if (Linked(path)) { return (null, "a link is in the record's path"); }
            if (Linked(Path.Combine(root, LockName))) { return (null, "a link is in the lock's path"); }
            using var writer = Lock(root, out var created);
            if (writer is null) { return (null, "another writer holds the record"); }
            // The lock's name is durable before the high-water it holds is relied on (#8828 review).
            if (created) { SyncDirectory(root); }
            var disk = Read(root);
            if (expected is null ? disk.Read == StateRead.Ok : disk.State != expected) { return (null, "the record changed since it was read"); }
            long generation;
            try { generation = checked(Math.Max(Math.Max(disk.State?.Generation ?? 0, HighWater(writer)), next.Generation - 1) + 1); }
            catch (OverflowException) { return (null, "the generation can go no higher"); }
            var written = next with { Generation = generation };
            var json = Kept(path);
            json["Current"] = Node(written.Current);
            json["Previous"] = Node(written.Previous);
            json["Pending"] = Node(written.Pending);
            json["Generation"] = written.Generation;
            json["FailedProofs"] = new JsonArray([.. written.FailedProofs.Select(p => (JsonNode)new JsonObject
                { ["Version"] = p.Version, ["Count"] = p.Count, ["LastAt"] = p.LastAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture) })]);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(json);
            if (bytes.Length > Limit) { return (null, "the next record is larger than a record may be"); }
            // With the lock held no other write is under way, so a staged record here is one a cut left; one that will not go
            // is left for the next write.
            foreach (var left in Directory.GetFiles(root, ".state-*.tmp"))
            {
                try { File.Delete(left); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            at?.Invoke("staging");
            using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { file.Write(bytes); file.Flush(flushToDisk: true); }
            at?.Invoke("staged");
            HighWater(writer, written.Generation);
            at?.Invoke("marked");
            // One rename: a reader sees the old record or the new one, and a power cut leaves one of them whole.
            // On Windows the rename is written through (#8828 review): it is on the disk, not only in the cache, before "replaced".
            // Elsewhere the rename is durable once the folder holding it is synced (#8828 review).
            if (!OperatingSystem.IsWindows()) { File.Move(staging, path, overwrite: true); SyncDirectory(root); }
            else if (!MoveFileEx(staging, path, 0x9)) { throw new IOException("write-through replace failed", Marshal.GetHRForLastWin32Error()); } // REPLACE_EXISTING | WRITE_THROUGH
            at?.Invoke("replaced");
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

    [DllImport("kernel32", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool MoveFileEx(string from, string to, int flags);

    // Unix makes a create or rename durable only once its directory is fsynced. Windows has no managed directory flush;
    // the record's replace is written through there instead.
    static void SyncDirectory(string directory)
    {
        if (OperatingSystem.IsWindows()) { return; }
        var closeOnExec = OperatingSystem.IsLinux() ? 0x80000 : OperatingSystem.IsMacOS() ? 0x1000000 : 0;
        using var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle((nint)OpenUnix(directory, closeOnExec), ownsHandle: true);
        if (handle.IsInvalid || SyncUnix(handle) != 0) { throw new IOException($"record directory sync failed ({Marshal.GetLastPInvokeError()})"); }
    }
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)] static extern int SyncUnix(Microsoft.Win32.SafeHandles.SafeFileHandle handle);

    const string LockName = ".state.lock";
    const uint OpenReparsePoint = 0x00200000;

    // A handle, so a writer that dies lets go by itself. Tried for a second and then given up: a hung writer delays
    // this look, and the next look tries again. The lock is opened as itself, never through a link, so nothing is
    // made or held where a link points: on Windows a handle that is a link is let go, whenever the link was put there.
    internal static FileStream? Lock(string root, Func<Microsoft.Win32.SafeHandles.SafeFileHandle, FileAttributes>? attributes = null) =>
        Lock(root, out _, attributes);

    // Reports whether this take made the lock, so its name can be synced before the high-water it holds is relied on.
    internal static FileStream? Lock(string root, out bool created, Func<Microsoft.Win32.SafeHandles.SafeFileHandle, FileAttributes>? attributes = null)
    {
        var path = Path.Combine(root, LockName);
        for (var tries = 0; ; tries++)
        {
            created = false;
            try
            {
                if (!OperatingSystem.IsWindows()) { return UnixLock(path, out created); }
                var handle = CreateFileW(path, 0xC0000000, FileShare.None, 0, FileMode.OpenOrCreate, OpenReparsePoint, 0);
                if (handle.IsInvalid)
                {
                    var error = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
                    handle.Dispose();
                    // Held by another writer (sharing or lock violation): tried again. Anything else: not taken.
                    if (error is 32 or 33) { throw new IOException("the lock is held"); }
                    return null;
                }
                // OPEN_ALWAYS sets ERROR_ALREADY_EXISTS when the lock was there before.
                created = System.Runtime.InteropServices.Marshal.GetLastPInvokeError() != 183;
                // Let go on every way out but the one that hands it on: a look that throws must not leave it to the GC.
                FileStream? taken = null;
                try { return taken = ((attributes ?? File.GetAttributes)(handle) & FileAttributes.ReparsePoint) == 0 ? new FileStream(handle, FileAccess.ReadWrite, 1) : null; }
                finally { if (taken is null) { handle.Dispose(); } }
            }
            catch (Exception e) when (e is DirectoryNotFoundException or UnauthorizedAccessException) { return null; }
            catch (IOException) when (tries < 20) { Thread.Sleep(50); }
            catch (IOException) { return null; }
        }
    }

    // Made with O_CREAT|O_EXCL, which never follows a link, even a dangling one; one already there is opened with
    // O_NOFOLLOW, so a link put there at any time is refused, not opened through. Held, as FileShare.None is, by flock.
    static FileStream? UnixLock(string path, out bool created)
    {
        created = false;
        try { var made = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None); created = true; return made; }
        catch (IOException e) when (e is not DirectoryNotFoundException) { }
        var linux = OperatingSystem.IsLinux();
        // Linux ARM and PowerPC override the generic O_NOFOLLOW value.
        var noFollow = !linux ? 0x100 : System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture is
            System.Runtime.InteropServices.Architecture.Arm or System.Runtime.InteropServices.Architecture.Arm64
            or System.Runtime.InteropServices.Architecture.Armv6 or System.Runtime.InteropServices.Architecture.Ppc64le ? 0x8000 : 0x20000;
        // O_RDWR, O_CLOEXEC, and O_NONBLOCK so a FIFO put there is not waited on.
        var flags = 2 | noFollow | (linux ? 0x80000 | 0x800 : 0x1000000 | 4);
        var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle(OpenUnix(path, flags), ownsHandle: true);
        if (handle.IsInvalid)
        {
            var error = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
            handle.Dispose();
            // Gone since the try to make it (ENOENT): tried again. A link (ELOOP) or anything else: not taken.
            if (error == 2) { throw new IOException("the lock went away"); }
            return null;
        }
        FileStream? taken = null;
        try
        {
            // LOCK_EX | LOCK_NB. Held by another writer: tried again.
            if (FlockUnix(handle, 2 | 4) != 0) { throw new IOException("the lock is held"); }
            return taken = new FileStream(handle, FileAccess.ReadWrite, 1);
        }
        finally { if (taken is null) { handle.Dispose(); } }
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "open", SetLastError = true)]
    static extern int OpenUnix(string path, int flags);

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    static extern int FlockUnix(Microsoft.Win32.SafeHandles.SafeFileHandle handle, int operation);

    // The highest generation written here (#8403 C6), kept in the lock before the record it names: a record rebuilt
    // from damage carries on above it, so no copy read before the damage matches one written after. Two slots, each
    // 19 digits, a space and 8 hex digits of their SHA-256; a write goes over the lower or unreadable one only, so a
    // power cut tearing it leaves the higher whole, and a torn slot fails its check rather than reading lower (#8828).
    const int MarkSlot = 28;

    static long HighWater(FileStream held) => HighWater(held, out _);

    static long HighWater(FileStream held, out int lower)
    {
        var bytes = new byte[MarkSlot * 2];
        held.Position = 0;
        var read = held.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        var first = Kept(bytes.AsSpan(0, Math.Min(read, MarkSlot)));
        var second = read > MarkSlot ? Kept(bytes.AsSpan(MarkSlot, read - MarkSlot)) : 0;
        lower = first <= second ? 0 : 1;
        return Math.Max(first, second);
    }

    static long Kept(ReadOnlySpan<byte> slot) =>
        slot.Length == MarkSlot && slot[19] == (byte)' ' && slot[20..].SequenceEqual(Check(slot[..19]))
        && long.TryParse(slot[..19], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var high) ? high : 0;

    static byte[] Check(ReadOnlySpan<byte> digits) =>
        System.Text.Encoding.ASCII.GetBytes(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(digits), 0, 4));

    static void HighWater(FileStream held, long generation)
    {
        HighWater(held, out var lower);
        var digits = System.Text.Encoding.ASCII.GetBytes(generation.ToString("D19", System.Globalization.CultureInfo.InvariantCulture));
        held.Position = lower * MarkSlot;
        held.Write([.. digits, (byte)' ', .. Check(digits)]);
        held.Flush(flushToDisk: true);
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
