using System.Text.Json;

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
    // Empty when the pointer is unreadable or damaged: an installed host trusts no folder it cannot name (fails closed).
    public static IReadOnlyList<string>? NamedEntries(string payload, string entry)
    {
        try
        {
            if (InstallRoot(payload) is not { } root) { return null; }
            var pointer = Path.Combine(root, "active-slot.json");
            NoLinksBelow(root, pointer);
            if (!File.Exists(pointer)) { return Existing(root, Path.Combine(root, "current", entry)) is { } current ? [current] : []; }
            using var document = Read(pointer);
            if (document.RootElement.ValueKind != JsonValueKind.Object) { return []; }
            var named = new List<string>(2);
            foreach (var key in (string[])["Current", "Previous"])
            {
                if (!document.RootElement.TryGetProperty(key, out var target) || target.ValueKind == JsonValueKind.Null) { continue; }
                if (SlotName(target) is not { } name) { return []; }
                var verified = Path.Combine(root, "slots", name + ".verified.json");
                NoLinksBelow(root, verified);
                if (!File.Exists(verified) || new FileInfo(verified).Length is <= 0 or > 1 << 20) { continue; }
                if (Existing(root, Path.Combine(root, "slots", name, entry)) is { } executable) { named.Add(executable); }
            }
            return named;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException or InvalidOperationException) { return []; }
    }

    static string? InstallRoot(string payload)
    {
        payload = Path.TrimEndingDirectorySeparator(Path.GetFullPath(payload));
        var parent = Path.GetDirectoryName(payload);
        var root = string.Equals(Path.GetFileName(payload), "current", StringComparison.OrdinalIgnoreCase) ? parent
            : parent is not null && string.Equals(Path.GetFileName(parent), "slots", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(parent) : null;
        return root is not null && File.Exists(Path.Combine(root, "Update.exe")) ? root : null;
    }

    static JsonDocument Read(string pointer)
    {
        using var file = new FileStream(pointer, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length is <= 0 or > 16 * 1024) { throw new InvalidDataException("Slot pointer size."); }
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return JsonDocument.Parse(bytes, new() { AllowDuplicateProperties = false, MaxDepth = 8 });
    }

    // The <name> of a pointer target's Slot.RelativePath, exactly slots/<name>; null otherwise.
    static string? SlotName(JsonElement target) =>
        target.ValueKind == JsonValueKind.Object && target.TryGetProperty("Slot", out var slot) && slot.ValueKind == JsonValueKind.Object
        && slot.TryGetProperty("RelativePath", out var relative) && relative.ValueKind == JsonValueKind.String
        && relative.GetString()!.Replace('\\', '/').Split('/') is ["slots", { Length: > 0 } name]
        && name is not ("." or "..") && name.IndexOfAny([.. Path.GetInvalidFileNameChars(), ':']) < 0 ? name : null;

    static string? Existing(string root, string executable)
    {
        NoLinksBelow(root, executable);
        return File.Exists(executable) ? executable : null;
    }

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
