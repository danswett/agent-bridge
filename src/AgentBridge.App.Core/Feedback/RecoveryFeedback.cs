using System.Security.Cryptography;
using System.Text.Json;

namespace AgentBridge.App.Core.Feedback;

// Recovery never falls through to the free-text feedback collector or its deny-list redaction.
static class RecoveryFeedback
{
    public static FeedbackGatherResult Build(PreviousRun run, DateTimeOffset createdAt)
    {
        var id = RandomNumberGenerator.GetBytes(16);
        var component = HostCrashOffer.IsComponent(run) ? run.Component : null;
        // #7765: read from the marker, so checked again before it is sent; none for a hang or an unclean exit.
        var frames = run.Crash is null ? null : CrashFrames.Kept(run.Frames);
        // #5847: the page the app showed, checked again as it is read from the marker; none for a host or hook crash.
        var page = component is null && (run.Crash is not null || run.Hang is not null) ? CrashPage.Of(run.Page) : null;
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, NewLine = "\n" }))
        {
            w.WriteStartObject();
            w.WriteString("schema", FeedbackLimits.Schema);
            w.WriteString("bundleId", Convert.ToBase64String(id).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
            w.WriteString("createdAt", createdAt.ToUniversalTime());
            w.WriteStartObject("recovery");
            w.WriteString("Version", VersionOf(run.Version));
            w.WriteString("Stage", run.Crash is not null ? "crash" : run.Hang is not null ? "hang" : run.Unclean ? "unclean-exit" : "clean-exit");
            w.WriteString("StartedAt", run.StartedAt?.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            w.WriteString("HangAt", run.Hang?.At.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            if (run.Hang is { SecondsStalled: var seconds } && double.IsFinite(seconds) && seconds >= 0) { w.WriteNumber("SecondsStalled", seconds); }
            else { w.WriteNull("SecondsStalled"); }
            w.WriteString("ExceptionType", ExceptionType(run.Crash));
            if (run.CrashHResult is { } hresult) { w.WriteNumber("HResult", hresult); }
            else { w.WriteNull("HResult"); }
            if (run.UncleanExits is >= 1 and <= UncleanExitCount.Max) { w.WriteNumber("UncleanExits", run.UncleanExits.Value); }
            else { w.WriteNull("UncleanExits"); }
            // #742: a host or hook crash names its component; an app report has none, as before.
            if (component is not null) { w.WriteString("Component", component); }
            if (frames is not null)
            {
                w.WriteStartArray("Frames");
                foreach (var frame in frames) { w.WriteStringValue(frame); }
                w.WriteEndArray();
            }
            if (page is not null) { w.WriteString("Page", page); }
            w.WriteEndObject();
            w.WriteEndObject();
        }
        if (buffer.Length > FeedbackLimits.MaxBundleBytes) { return new FeedbackGatherResult.Refused(FeedbackRefusalReason.BundleTooLarge); }
        return new FeedbackGatherResult.Ready(Restore(buffer.ToArray(), id, createdAt, component, frames is not null));
    }

    public const string HostComponent = HostCrashOffer.Component;

    // The row a person reads under "What's included" says so when the report names methods (#7765).
    internal static FeedbackBundle Restore(byte[] bytes, byte[] id, DateTimeOffset createdAt, string? component = null, bool frames = false) => new(bytes, id, createdAt,
        [new("recovery", component switch { HostComponent => "Host crash", HostCrashOffer.HookComponent => "Hook crash", _ => "Previous app run" },
            (frames ? "Structured metadata and the names of the app's own methods the error passed through." : "Structured metadata only.")
                + " Diagnostic text, names, machine/session identifiers, notes, images and turns are excluded.", bytes.Length, false)]);

    public static bool IsAllowed(JsonElement root)
    {
        if (!Fields(root, "schema", "bundleId", "createdAt", "recovery")
            || root.GetProperty("schema").ValueKind != JsonValueKind.String
            || root.GetProperty("schema").GetString() != FeedbackLimits.Schema
            || !Date(root.GetProperty("createdAt"), false)) { return false; }
        var r = root.GetProperty("recovery");
        // UncleanExits (#6741) is optional, so a report stored before it existed stays valid.
        var exits = r.TryGetProperty("UncleanExits", out var count);
        // Component (#742) is optional too, and only ever the host or the hook.
        var component = r.TryGetProperty("Component", out var named);
        // Frames (#7765) is optional too, and exactly what CrashFrames.Kept writes.
        var frames = r.TryGetProperty("Frames", out var listed);
        // Page (#5847) is optional too, and only ever a nav tag or "other".
        var page = r.TryGetProperty("Page", out var shown);
        if (!Fields(r, ["Version", "Stage", "StartedAt", "HangAt", "SecondsStalled", "ExceptionType", "HResult",
                .. exits ? ["UncleanExits"] : Array.Empty<string>(), .. component ? ["Component"] : Array.Empty<string>(),
                .. frames ? ["Frames"] : Array.Empty<string>(), .. page ? ["Page"] : Array.Empty<string>()])
            || frames && !CrashFrames.IsAllowed(listed)
            || page && !(shown.ValueKind == JsonValueKind.String && CrashPage.IsAllowed(shown.GetString()))
            || exits && count.ValueKind != JsonValueKind.Null
                && !(count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var n) && n is >= 1 and <= UncleanExitCount.Max)
            || component && !(named.ValueKind == JsonValueKind.String && named.GetString() is HostComponent or HostCrashOffer.HookComponent)) { return false; }
        var duration = r.GetProperty("SecondsStalled");
        var hresult = r.GetProperty("HResult");
        return Text(r.GetProperty("Version"), VersionOf) && Text(r.GetProperty("ExceptionType"), ExceptionType)
            && r.GetProperty("Stage").ValueKind == JsonValueKind.String
            && r.GetProperty("Stage").GetString() is "crash" or "hang" or "unclean-exit" or "clean-exit"
            && Date(r.GetProperty("StartedAt"), true) && Date(r.GetProperty("HangAt"), true)
            && (duration.ValueKind == JsonValueKind.Null || duration.ValueKind == JsonValueKind.Number
                && duration.TryGetDouble(out var seconds) && double.IsFinite(seconds) && seconds >= 0)
            && (hresult.ValueKind == JsonValueKind.Null || hresult.ValueKind == JsonValueKind.Number && hresult.TryGetInt32(out _));
    }

    static bool Fields(JsonElement e, params string[] names)
    {
        var remaining = new HashSet<string>(names, StringComparer.Ordinal);
        return e.ValueKind == JsonValueKind.Object && e.EnumerateObject().All(p => remaining.Remove(p.Name)) && remaining.Count == 0;
    }
    static bool Date(JsonElement e, bool nullable) => nullable && e.ValueKind == JsonValueKind.Null
        || e.ValueKind == JsonValueKind.String && e.TryGetDateTimeOffset(out _);
    static bool Text(JsonElement e, Func<string?, string?> normalize) => e.ValueKind == JsonValueKind.Null
        || e.ValueKind == JsonValueKind.String && normalize(e.GetString()) is { } known && known == e.GetString();
    internal static string? VersionOf(string? value)
    {
        if (value is null || value.Length > 256) { return null; }
        var end = value.IndexOfAny(['-', '+']);
        var numeric = end < 0 ? value : value[..end];
        if (numeric.StartsWith('v')) { numeric = numeric[1..]; }
        return Version.TryParse(numeric, out var version) ? version.ToString() : null;
    }
    static string? ExceptionType(string? crash)
    {
        if (crash is null) { return null; }
        var end = crash.IndexOf('\n');
        var length = end < 0 ? crash.Length : end;
        if (length > 128) { return null; }
        var type = crash[..length].TrimEnd('\r');
        // Discard DescribeCrash's fixed suffix without interpreting its legacy HResult.
        if (type.Length > 11 && type[^11..].StartsWith(" 0x", StringComparison.Ordinal) && type[^8..].All(Uri.IsHexDigit))
        {
            type = type[..^11];
        }
        return type switch
        {
            "System.Exception" or "System.InvalidOperationException" or "System.NullReferenceException"
                or "System.ArgumentException" or "System.ArgumentNullException" or "System.ArgumentOutOfRangeException"
                or "System.ObjectDisposedException" or "System.TimeoutException" or "System.OutOfMemoryException"
                or "System.StackOverflowException" or "System.AccessViolationException" or "System.IO.IOException"
                or "System.OperationCanceledException" or "System.Threading.Tasks.TaskCanceledException"
                or "System.Runtime.InteropServices.COMException" or "Microsoft.UI.Xaml.LayoutCycleException" => type,
            _ => null,
        };
    }
}
