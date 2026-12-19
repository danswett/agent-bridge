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
    // root\slots\<name>). Those of the folders active-slot.json names, Current and Previous, each only once the slot has
    // been verified (its slots\<name>.verified.json, SlotPointer's); root\current only when there is no pointer. Null
    // when the folder is not a payload of an installation (no Update.exe), where the app beside the host is the app.
    // Empty when the pointer is unreadable or damaged: an installed host trusts no folder it cannot name (fails closed),
    // which also refuses the launcher's documented fallback to current\ for a damaged pointer (the ruling). The entries
    // are spelled from the installation root's final path (junctions, subst and short names resolved), the spelling a
    // caller's image is reported in. note hears, in plain words, why a folder was not trusted.
    public static IReadOnlyList<string>? NamedEntries(string payload, string entry, Action<string>? note = null)
    {
        string? root = null;
        try
        {
            if (InstallRoot(payload) is not { } spelled) { return null; }
            root = FinalRoot(spelled);
            var pointer = Path.Combine(root, "active-slot.json");
            NoLinksBelow(root, pointer);
            if (!Present(pointer)) { return Existing(root, Path.Combine(root, "current", entry)) is { } current ? [current] : []; }
            using var document = Read(pointer);
            var state = document.RootElement;
            if (!PointerShape(state)) { throw new InvalidDataException("not a slot pointer the launcher would load"); }
            var named = new List<string>(2);
            foreach (var key in (string[])["Current", "Previous"])
            {
                if (!state.TryGetProperty(key, out var target) || target.ValueKind == JsonValueKind.Null) { continue; }
                var name = SlotName(target)!;
                try
                {
                    var executable = Path.Combine(root, "slots", name, entry);
                    if (Existing(root, executable) is null) { note?.Invoke($"Slot {name} ({key}) has no {entry}; its app is not trusted."); continue; }
                    if (!Verified(root, name, target, entry, new FileInfo(executable).Length))
                    { note?.Invoke($"Slot {name} ({key}) has no verification that matches it; its app is not trusted until the slot is verified again."); continue; }
                    named.Add(executable);
                }
                catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
                { note?.Invoke($"Slot {name} ({key}) is not trusted: {e.Message}"); }
            }
            return named;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException or InvalidOperationException)
        {
            note?.Invoke($"The slot pointer in {root ?? payload} could not be read ({e.Message}); no app is trusted until it is repaired.");
            return [];
        }
    }

    static string? InstallRoot(string payload)
    {
        payload = Path.TrimEndingDirectorySeparator(Path.GetFullPath(payload));
        var parent = Path.GetDirectoryName(payload);
        var root = string.Equals(Path.GetFileName(payload), "current", StringComparison.OrdinalIgnoreCase) ? parent
            : parent is not null && string.Equals(Path.GetFileName(parent), "slots", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(parent) : null;
        return root is not null && Present(Path.Combine(root, "Update.exe")) ? root : null;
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
        return JsonDocument.Parse(bytes, new() { AllowDuplicateProperties = false, MaxDepth = 8 });
    }

    // What SlotPointer.LoadState (with CheckReference) accepts, and no more: exactly Current, Previous and Generation
    // (> 0), each target exactly {Slot, Package}, each Slot exactly {RelativePath, Version, Digest, ManifestIdentity}, and
    // its folder named <version>-<sha256>, as SlotPreparation names it.
    static bool PointerShape(JsonElement state) =>
        Only(state, "Current", "Previous", "Generation")
        && state.TryGetProperty("Generation", out var generation) && generation.ValueKind == JsonValueKind.Number && generation.TryGetInt64(out var g) && g > 0
        && state.TryGetProperty("Current", out var current) && SlotName(current) is not null
        && (!state.TryGetProperty("Previous", out var previous) || previous.ValueKind == JsonValueKind.Null || SlotName(previous) is not null);

    static bool Only(JsonElement element, params string[] names) =>
        element.ValueKind == JsonValueKind.Object && element.EnumerateObject().All(p => names.Contains(p.Name, StringComparer.Ordinal));

    static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // The <name> of a well-formed pointer target, its Slot.RelativePath exactly slots/<name>; null otherwise.
    static string? SlotName(JsonElement target)
    {
        if (!Only(target, "Slot", "Package") || !target.TryGetProperty("Slot", out var slot)
            || !Only(slot, "RelativePath", "Version", "Digest", "ManifestIdentity") || Text(slot, "ManifestIdentity") is null
            || Text(slot, "Version") is not { } version || !Regex.IsMatch(version, @"\A[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?\z")
            || !slot.TryGetProperty("Digest", out var digest) || !Only(digest, "Algorithm", "Hex") || Text(digest, "Hex") is not { } hex
            || !Regex.IsMatch(hex, Text(digest, "Algorithm") switch { "SHA256" => @"\A[0-9a-fA-F]{64}\z", "SHA1" => @"\A[0-9a-fA-F]{40}\z", _ => @"\b\B" })
            || Text(target, "Package") is not { } package || package.Split('/') is not ["packages", { } file] || !Safe(file)
            || Text(slot, "RelativePath")?.Replace('\\', '/').Split('/') is not ["slots", { } name] || !Safe(name)) { return null; }
        var sha256 = Text(digest, "Algorithm") == "SHA256" ? hex.ToLowerInvariant() : null;
        return name.StartsWith(version.ToLowerInvariant() + "-", StringComparison.Ordinal)
            && Regex.IsMatch(name[(version.Length + 1)..], @"\A[0-9a-f]{64}\z") && (sha256 is null || name.EndsWith(sha256, StringComparison.Ordinal)) ? name : null;
    }

    // SlotPayloadRules.SafeRelative for one segment.
    static bool Safe(string segment) => segment.Length > 0 && segment is not ("." or "..") && !segment.EndsWith('.') && !segment.EndsWith(' ')
        && !segment.Any(c => c < 32 || "<>:\"|?*~/\\".Contains(c))
        && !Regex.IsMatch(segment, @"\A(?:CON(?:IN\$|OUT\$)?|PRN|AUX|NUL|(?:COM|LPT)[0-9\u00B9\u00B2\u00B3])(?:\.|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // The slot's kept verification (SlotPointer.Remember's <name>.verified.json) binds this target and this app: its
    // Target is the pointer's, exactly, and it lists the entry at the length the file has. Cheap on purpose, no hashing per
    // lookup: the launcher hashes each payload file against the same record when it runs one.
    static bool Verified(string root, string name, JsonElement target, string entry, long length)
    {
        var path = Path.Combine(root, "slots", name + ".verified.json");
        NoLinksBelow(root, path);
        if (!Present(path)) { return false; }
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length is <= 0 or > 1 << 20) { return false; }
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        try
        {
            using var document = JsonDocument.Parse(bytes, new() { AllowDuplicateProperties = false, MaxDepth = 8 });
            var verified = document.RootElement;
            return Only(verified, "Target", "PackageLength", "Files", "Required")
                && verified.TryGetProperty("Target", out var bound) && JsonElement.DeepEquals(bound, target)
                && verified.TryGetProperty("Files", out var files) && files.ValueKind == JsonValueKind.Array
                && files.EnumerateArray().Any(f => f.ValueKind == JsonValueKind.Object
                    && string.Equals(Text(f, "Name"), entry, StringComparison.OrdinalIgnoreCase)
                    && f.TryGetProperty("Length", out var l) && l.ValueKind == JsonValueKind.Number && l.TryGetInt64(out var n) && n == length);
        }
        catch (JsonException) { return false; }
    }

    static string? Existing(string root, string executable)
    {
        NoLinksBelow(root, executable);
        return Present(executable) ? executable : null;
    }

    // The installation root's final path: what a caller's image is reported under (QueryFullProcessImageNameW gives the
    // path behind junctions, symbolic links and subst drives, with long names). Unresolvable fails closed.
    static string FinalRoot(string root)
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
