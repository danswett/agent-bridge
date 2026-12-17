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
