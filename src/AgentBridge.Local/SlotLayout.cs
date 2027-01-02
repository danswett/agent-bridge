using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace AgentBridge.Local;

// C5 and C6 of docs/design/update-coordinator.md, shared by the app, the host and the launcher: the activation setting
// (slot-activation.json in the install root, written only by App.Core's SlotActivation.Set) and whether a host-side native
// install must refuse because slots are in use. Off when absent, unreadable or damaged.
public static class SlotLayout
{
    public const string ActivationFile = "slot-activation.json";

    // Exactly {"On": <bool>, "ChangedAt": <UTC time>}, each once; anything else is off.
    public static bool ActivationOn(string root)
    {
        var path = Path.Combine(Path.GetFullPath(root), ActivationFile);
        try
        {
            NoLinks(path);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= 0 or > 1024) { return false; }
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            using var document = JsonDocument.Parse(bytes, new() { AllowDuplicateProperties = false, MaxDepth = 2 });
            bool? on = null; DateTimeOffset? changed = null;
            if (document.RootElement.ValueKind != JsonValueKind.Object) { return false; }
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name == "On" && property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False) { on = property.Value.GetBoolean(); }
                else if (property.Name == "ChangedAt" && property.Value.ValueKind == JsonValueKind.String && property.Value.TryGetDateTimeOffset(out var at)) { changed = at; }
                else { return false; }
            }
            return on == true && changed is { Offset.Ticks: 0 };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { return false; }
    }

    // A native (Update.exe) install replaces root\current, which slots no longer run from: refused once the setting is on
    // or a slot is active (its pointer), never on the [slot-apply-v1] marker alone, which every hostw carries. Not for the
    // bootstrap ledger (stable-entry.json) alone (#7820): without a pointer the root aliases resolve current, which is
    // then what runs, after slots were turned off or a first attempt that failed past the ledger.
    public static bool RefusesNativeApply(string root) => ActivationOn(root) || File.Exists(Path.Combine(root, "active-slot.json"));

    // The entry point (AgentBridge.exe, say) of the slot that active-slot.json names as current, for a payload folder
    // (root\current or root\slots\<name>) of an installation; null when there is no pointer, the folder is not a
    // payload of one, or anything is unreadable, damaged or a reparse point. A host keeps running from the payload it
    // started in after a slot switch, while the app beside it starts from the new slot (#8338).
    public static string? ActiveEntry(string payload, string entry)
    {
        try
        {
            payload = Path.TrimEndingDirectorySeparator(Path.GetFullPath(payload));
            var parent = Path.GetDirectoryName(payload);
            var root = string.Equals(Path.GetFileName(payload), "current", StringComparison.OrdinalIgnoreCase) ? parent
                : parent is not null && string.Equals(Path.GetFileName(parent), "slots", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(parent) : null;
            if (root is null || !File.Exists(Path.Combine(root, "Update.exe"))) { return null; }
            var pointer = Path.Combine(root, "active-slot.json");
            NoLinks(pointer);
            using var file = new FileStream(pointer, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= 0 or > 16 * 1024) { return null; }
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            using var document = JsonDocument.Parse(bytes, new() { AllowDuplicateProperties = false, MaxDepth = 8 });
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("Current", out var current) || current.ValueKind != JsonValueKind.Object
                || !current.TryGetProperty("Slot", out var slot) || slot.ValueKind != JsonValueKind.Object
                || !slot.TryGetProperty("RelativePath", out var relative) || relative.GetString() is not { } path
                || path.Replace('\\', '/').Split('/') is not ["slots", { Length: > 0 } name]
                || name is "." or ".." || name.IndexOfAny([.. Path.GetInvalidFileNameChars(), ':']) >= 0) { return null; }
            var executable = Path.Combine(root, "slots", name, entry);
            NoLinks(executable);
            return File.Exists(executable) ? executable : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException or InvalidOperationException) { return null; }
    }

    // #8254, ruling (a) of #8415: the app entries an installed host trusts, for a payload folder (root\current or
    // root\slots\<name>). Those of the folders active-slot.json names, Current and Previous: Previous only once verified
    // (its slots\<name>.verified.json, SlotPointer's), Current also when it has no kept verification at all (Fable's
    // Ruling A: SlotPointer.Remember is best-effort, and the launcher starts a pinned Current without one), never when a
    // kept verification is there and does not match. root\current only when there is no pointer, or when the pointer is
    // damaged, unreadable or names no usable folder, or a read cannot tell: then the list is what SlotEntry's
    // LegacyFallback would start, current\<entry> if it is there and not a link (Fable's Ruling B), and note hears one
    // line saying so and why. Not when Current is refused for a kept verification that does not match and no Previous
    // is usable: the launcher verifies that slot again in full and starts current\ only if that and a repair fail, which
    // cannot be told beforehand, so nothing is trusted then (Fable's design call). Null when the folder is not a payload
    // of an installation (no Update.exe), where the app
    // beside the host is the app. The entries are spelled from the installation root's final path (junctions, subst and
    // short names resolved), the spelling a caller's image is reported in. note hears, in plain words, why a folder was
    // not trusted.
    public static IReadOnlyList<string>? NamedEntries(string payload, string entry, Action<string>? note = null)
    {
        if (RootOf(payload) is not { } spelled) { return null; }
        try
        {
            if (!Present(Path.Combine(spelled, "Update.exe"))) { return null; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        { return Fallback(spelled, entry, $"whether {Path.Combine(spelled, "Update.exe")} is there could not be told ({e.Message})", note); }
        string root;
        try { root = FinalRoot(spelled); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        { return Fallback(spelled, entry, $"the installation root's final path could not be resolved ({e.Message})", note); }
        var pointer = Path.Combine(root, "active-slot.json");
        JsonDocument document;
        try
        {
            NoLinksBelow(root, pointer);
            if (!Present(pointer)) { return Existing(root, Path.Combine(root, "current", entry)) is { } current ? [current] : []; }
            document = Read(pointer);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException)
        { return Fallback(root, entry, $"the slot pointer could not be read ({e.Message})", note); }
        using (document)
        {
            var state = document.RootElement;
            bool shaped;
            // A string that cannot be decoded (a lone surrogate) makes LoadState throw, which the launcher reads as damaged.
            try { shaped = PointerShape(state); }
            catch (InvalidOperationException) { shaped = false; }
            if (!shaped) { return Fallback(root, entry, "the slot pointer is not one the launcher would load", note); }
            var named = new List<string>(2);
            var refused = new List<string>(2);
            string? mismatched = null;
            string? unbound = null;
            foreach (var key in (string[])["Current", "Previous"])
            {
                if (!state.TryGetProperty(key, out var target) || target.ValueKind == JsonValueKind.Null) { continue; }
                var name = SlotName(target)!;
                if (!Bound(target, name))
                {
                    // The launcher loads a pointer whose folder name does not bind its version and digest (CheckReference
                    // does not tie them), so that is no reason to fall back to current\; such a folder was not made by
                    // SlotPreparation, so it is not trusted, and an unbound Current trusts nothing (refuse, never fall back).
                    if (key == "Current") { unbound = name; }
                    refused.Add($"Slot {name} ({key}) is not named for its version and digest; its app is not trusted.");
                    continue;
                }
                try
                {
                    var executable = Path.Combine(root, "slots", name, entry);
                    if (Existing(root, executable) is null) { refused.Add($"Slot {name} ({key}) has no {entry}; its app is not trusted."); continue; }
                    switch (Verified(root, name, target, entry, new FileInfo(executable).Length))
                    {
                        case Verification.Matches: break;
                        // Only a SHA256 name binds the digest; a SHA1 folder is named for the package's SHA256, which the
                        // pointer does not carry, so that Current needs a kept verification that matches (#8485 review).
                        case Verification.Absent when key == "Current" && Text(target.GetProperty("Slot").GetProperty("Digest"), "Algorithm") == "SHA256":
                            note?.Invoke($"Slot {name} (Current) was accepted without a kept verification.");
                            break;
                        default:
                            if (key == "Current") { mismatched = name; }
                            refused.Add($"Slot {name} ({key}) has no verification that matches it; its app is not trusted until the slot is verified again.");
                            continue;
                    }
                    named.Add(executable);
                }
                catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or ArgumentException)
                { refused.Add($"Slot {name} ({key}) is not trusted: {e.Message}"); }
            }
            if (named.Count == 0 && mismatched is not null)
            {
                // Fable's design call on #8485: for a Current whose kept verification does not match, SlotEntry.Current ->
                // SlotPointer.Read -> Restore -> Launch finds Recall null and verifies the slot again with a full Pin, which
                // rewrites the kept file and starts the slot; LegacyFallback (current\) runs only if that Pin and a Repair
                // both fail, which the host cannot tell beforehand. So current\ is not trusted; once the launcher has
                // verified the slot again, the next check (namedApps runs per call) accepts it.
                note?.Invoke($"In {root}, slot {mismatched} (Current) has no kept verification that matches it, and no usable Previous; the launcher verifies it again in full before starting it and starts current\\ only if that and a repair fail, which cannot be told beforehand, so no app is trusted until the slot is verified again."
                    + (refused.Count > 1 ? " " + string.Join(" ", refused.Where(r => !r.Contains("(Current)"))) : ""));
                return [];
            }
            if (named.Count == 0 && unbound is not null)
            {
                note?.Invoke($"In {root}, slot {unbound} (Current) is not named for its version and digest, and no usable Previous; the launcher would start it, not current\\, so no app is trusted."
                    + (refused.Count > 1 ? " " + string.Join(" ", refused.Where(r => !r.Contains("(Current)"))) : ""));
                return [];
            }
            if (named.Count == 0) { return Fallback(root, entry, "the slot pointer names no usable folder: " + string.Join(" ", refused), note); }
            foreach (var reason in refused) { note?.Invoke(reason); }
            return named;
        }
    }

    // What SlotEntry.LegacyFallback would start: current\<entry>, if it is there and not a link; told in one line.
    static IReadOnlyList<string> Fallback(string root, string entry, string why, Action<string>? note)
    {
        var legacy = Path.Combine(root, "current", entry);
        try
        {
            if (Existing(root, legacy) is { } current)
            {
                note?.Invoke($"In {root}, {why}; trusting the app the launcher falls back to, {current}.");
                return [current];
            }
            note?.Invoke($"In {root}, {why}; the launcher's fallback {legacy} is not there either, so no app is trusted.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        { note?.Invoke($"In {root}, {why}; the launcher's fallback {legacy} is not trusted either ({e.Message}), so no app is trusted."); }
        return [];
    }

    static string? RootOf(string payload)
    {
        payload = Path.TrimEndingDirectorySeparator(Path.GetFullPath(payload));
        var parent = Path.GetDirectoryName(payload);
        return string.Equals(Path.GetFileName(payload), "current", StringComparison.OrdinalIgnoreCase) ? parent
            : parent is not null && string.Equals(Path.GetFileName(parent), "slots", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(parent) : null;
    }

    // Whether a file is there: false only when it is known to be absent; anything that cannot tell throws (fails closed).
    static bool Present(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.Directory) == 0; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    static JsonDocument Read(string pointer)
    {
        using var file = new FileStream(pointer, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length is <= 0 or > 8192) { throw new InvalidDataException("slot pointer size"); }
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return JsonDocument.Parse(WithoutBom(bytes), new() { AllowDuplicateProperties = false, MaxDepth = 8 });
    }

    // The pointer's target for slots/<name>, which a launch's Recall requires a kept verification's Target to equal
    // (#10783); null when there is no pointer a launcher would load, or it does not name that folder. A pointer that is
    // there and cannot be read now (held open, denied) throws: that is not knowing, and is no reason to drop anything.
    internal static JsonElement? PointerTarget(string root, string name)
    {
        try
        {
            var pointer = Path.Combine(root, "active-slot.json");
            NoLinksBelow(root, pointer);
            Updates.InstallStateFile.BeforeOpen.Value?.Invoke(pointer);
            using var document = Read(pointer);
            return PointerShape(document.RootElement) && ((string[])["Current", "Previous"]).Select(k => document.RootElement.TryGetProperty(k, out var t) ? t : default)
                .FirstOrDefault(t => t.ValueKind == JsonValueKind.Object && string.Equals(SlotName(t), name, StringComparison.OrdinalIgnoreCase)) is { ValueKind: JsonValueKind.Object } target
                ? target.Clone() : null;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or InvalidDataException or JsonException or ArgumentException or InvalidOperationException) { return null; }
    }

    // What SlotPointer.LoadState (with CheckReference) accepts, and no more: exactly Current, Previous and Generation
    // (> 0), each target exactly {Slot, Package}, each Slot exactly {RelativePath, Version, Digest, ManifestIdentity}, and
    // its folder slots/<safe name>. Whether the name binds the version and digest is not part of it (the launcher loads
    // such a pointer); Bound checks that per folder. An aligned copy, not the parser itself (this
    // assembly cannot reference App.Core): a change to either must be made to both. The pointer's shape is frozen for the
    // hosts in the field, which read anything else as damaged and fall back to current\; new state (Pending, say) goes in
    // a new file, never a new member here.
    static bool PointerShape(JsonElement state) =>
        Only(state, "Current", "Previous", "Generation")
        && state.TryGetProperty("Generation", out var generation) && generation.ValueKind == JsonValueKind.Number && generation.TryGetInt64(out var g) && g > 0
        && state.TryGetProperty("Current", out var current) && SlotName(current) is not null
        && (!state.TryGetProperty("Previous", out var previous) || previous.ValueKind == JsonValueKind.Null || SlotName(previous) is not null);

    static bool Only(JsonElement element, params string[] names) =>
        element.ValueKind == JsonValueKind.Object && element.EnumerateObject().All(p => names.Contains(p.Name, StringComparer.Ordinal));

    static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // The <name> of a target SlotPointer.CheckReference accepts, its Slot.RelativePath exactly slots/<name>; null otherwise.
    internal static string? SlotName(JsonElement target)
    {
        if (!Only(target, "Slot", "Package") || !target.TryGetProperty("Slot", out var slot)
            || !Only(slot, "RelativePath", "Version", "Digest", "ManifestIdentity") || Text(slot, "ManifestIdentity") is null
            || Text(slot, "Version") is not { } version || !Regex.IsMatch(version, @"\A[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?\z")
            || !slot.TryGetProperty("Digest", out var digest) || !Only(digest, "Algorithm", "Hex") || Text(digest, "Hex") is not { } hex
            || !Regex.IsMatch(hex, Text(digest, "Algorithm") switch { "SHA256" => @"\A[0-9a-fA-F]{64}\z", "SHA1" => @"\A[0-9a-fA-F]{40}\z", _ => @"\b\B" })
            || Text(target, "Package") is not { } package || package.Split('/') is not ["packages", { } file] || !Safe(file)
            || Text(slot, "RelativePath")?.Replace('\\', '/').Split('/') is not ["slots", { } name] || !Safe(name)) { return null; }
        return name;
    }

    // Whether a target SlotName accepts has its folder named <version>-<sha256>, as SlotPreparation names it. For a SHA1
    // target that SHA256 is the package's, which the pointer does not carry, so the name binds only the version.
    internal static bool Bound(JsonElement target, string name)
    {
        var slot = target.GetProperty("Slot");
        var version = Text(slot, "Version")!;
        var digest = slot.GetProperty("Digest");
        var sha256 = Text(digest, "Algorithm") == "SHA256" ? Text(digest, "Hex")!.ToLowerInvariant() : null;
        return name.StartsWith(version.ToLowerInvariant() + "-", StringComparison.Ordinal)
            && Regex.IsMatch(name[(version.Length + 1)..], @"\A[0-9a-f]{64}\z") && (sha256 is null || name.EndsWith(sha256, StringComparison.Ordinal));
    }

    // SlotPayloadRules.SafeRelative for one segment.
    static bool Safe(string segment) => segment.Length > 0 && segment is not ("." or "..") && !segment.EndsWith('.') && !segment.EndsWith(' ')
        && !segment.Any(c => c < 32 || "<>:\"|?*~/\\".Contains(c))
        && !Regex.IsMatch(segment, @"\A(?:CON(?:IN\$|OUT\$)?|PRN|AUX|NUL|(?:COM|LPT)[0-9\u00B9\u00B2\u00B3])(?:\.|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    enum Verification { Absent, Matches, Mismatch }

    // The slot's kept verification (SlotPointer.Remember's <name>.verified.json) binds this target and this app: its
    // Target is the pointer's, exactly, and it lists the entry at the length the file has. Cheap on purpose, no hashing per
    // lookup: the launcher hashes each payload file against the same record when it runs one. Absent only when the file
    // is known not to be there; one that is there and cannot be read or matched is a Mismatch.
    static Verification Verified(string root, string name, JsonElement target, string entry, long length)
    {
        var path = Path.Combine(root, "slots", name + ".verified.json");
        // A linked record, or one whose attributes cannot be read, is there and not usable: Recall reads null for it and
        // the launcher verifies the slot again, so it is a Mismatch, never a reason to fall back to current\.
        try
        {
            NoLinksBelow(root, path);
            if ((File.GetAttributes(path) & FileAttributes.Directory) != 0) { return Verification.Mismatch; }
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return Verification.Absent; }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException) { return Verification.Mismatch; }
        byte[] bytes;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= 0 or > 1 << 20) { return Verification.Mismatch; }
            bytes = new byte[file.Length];
            file.ReadExactly(bytes);
        }
        // There but unreadable (held open, denied, gone mid-read): the launcher's Recall reads null for it too and verifies
        // the slot again in full, so it is a Mismatch, never a reason to trust current\.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Verification.Mismatch; }
        try
        {
            using var document = JsonDocument.Parse(WithoutBom(bytes), new() { AllowDuplicateProperties = false, MaxDepth = 8 });
            var verified = document.RootElement;
            return Only(verified, "Target", "PackageLength", "Files", "Required")
                && verified.TryGetProperty("Target", out var bound) && JsonElement.DeepEquals(bound, target)
                && verified.TryGetProperty("PackageLength", out var packageLength) && packageLength.ValueKind == JsonValueKind.Number
                    && packageLength.TryGetInt64(out var p) && p > 0
                && verified.TryGetProperty("Required", out var required) && required.ValueKind == JsonValueKind.Array
                    && required.EnumerateArray().All(r => r.ValueKind == JsonValueKind.String && SafeRelative(r.GetString()!))
                && verified.TryGetProperty("Files", out var files) && Recallable(files)
                && files.EnumerateArray().Any(f => string.Equals(Text(f, "Name"), entry, StringComparison.OrdinalIgnoreCase)
                    && f.GetProperty("Length").GetInt64() == length)
                ? Verification.Matches : Verification.Mismatch;
        }
        // A string that cannot be decoded (a lone surrogate) is read as damaged, as Recall reads it.
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return Verification.Mismatch; }
    }

    // The Files SlotPointer.Recall accepts, and no more: non-empty, each with a safe relative Name (unique, ignoring case),
    // a Length >= 0 and an uppercase SHA-256. An aligned copy of Recall's checks: a change to either must be made to both.
    static bool Recallable(JsonElement files)
    {
        if (files.ValueKind != JsonValueKind.Array || files.GetArrayLength() == 0) { return false; }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files.EnumerateArray())
        {
            if (f.ValueKind != JsonValueKind.Object || Text(f, "Name") is not { } fileName || !SafeRelative(fileName) || !names.Add(fileName)
                || Text(f, "Sha256") is not { } sha || !Regex.IsMatch(sha, @"\A[0-9A-F]{64}\z")
                || !f.TryGetProperty("Length", out var l) || l.ValueKind != JsonValueKind.Number || !l.TryGetInt64(out var n) || n < 0) { return false; }
        }
        return true;
    }

    // SlotPayloadRules.SafeRelative: '/'-separated segments, each one Safe.
    internal static bool SafeRelative(string path) => path.Length > 0 && path.Split('/').All(Safe);

    // LoadState and Recall parse from a stream, which skips a UTF-8 byte order mark; so does this.
    static ReadOnlyMemory<byte> WithoutBom(byte[] bytes) =>
        bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? bytes.AsMemory(3) : bytes;

    static string? Existing(string root, string executable)
    {
        NoLinksBelow(root, executable);
        return Present(executable) ? executable : null;
    }

    // The installation root's final path: what a caller's image is reported under (QueryFullProcessImageNameW gives the
    // path behind junctions, symbolic links and subst drives, with long names). Resolved once per root for the process's
    // life (a host run); an unresolvable root is not remembered, and throws.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> FinalRoots = new(StringComparer.OrdinalIgnoreCase);

    static string FinalRoot(string root) => FinalRoots.TryGetValue(root, out var known) ? known : FinalRoots.GetOrAdd(root, ResolveFinalRoot(root));

    static string ResolveFinalRoot(string root)
    {
        if (!OperatingSystem.IsWindows()) { return root; }
        using var handle = CreateFileW(root, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid) { throw new IOException($"the installation root cannot be opened ({Marshal.GetLastPInvokeError()})"); }
        var buffer = new char[32768];
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (length is 0 or >= 32768) { throw new IOException("the installation root has no final path"); }
        var path = new string(buffer, 0, (int)length);
        return Path.TrimEndingDirectorySeparator(path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + path[8..]
            : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path);
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, uint length, uint flags);

    // NoLinks for what lies below an installation's root only (#8415 Q2): a link at or above the root (a redirected
    // profile folder, say) is no reason for a host to refuse its own app, and whoever can make one can write the pointer
    // anyway. A link on the pointer, or at or below slots\ or current\, still refuses.
    static void NoLinksBelow(string root, string path)
    {
        for (string? current = path; current is not null && !string.Equals(current, root, StringComparison.OrdinalIgnoreCase);
            current = Path.GetDirectoryName(current))
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { continue; }
            if ((attributes & FileAttributes.ReparsePoint) != 0) { throw new InvalidDataException($"Slot activation refuses reparse points: {current}"); }
        }
    }

    static void NoLinks(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { continue; }
            if ((attributes & FileAttributes.ReparsePoint) != 0) { throw new InvalidDataException($"Slot activation refuses reparse points: {current}"); }
        }
    }
}
