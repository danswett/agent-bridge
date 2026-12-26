using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Host.Core.Diagnostics;

namespace AgentBridge.FeedbackInbox;

// What a private feedback issue says at a glance (owner ask, Dec 14): the kind of report, the app version, when the run began and
// when it was reported, the exception and the person's note. Built only from the decrypted bundle's own fields, each checked
// against a strict shape; anything else reads "unknown", so no sender-controlled text reaches the title, and the note is shown as
// an indented code block (no markdown, links or mentions). Private repository only; the full record stays in the comments.
internal static partial class FeedbackIssueSummary
{
    const int MaxNoteChars = 4000;

    // Names for the HRESULTs app crashes most often carry; any other is shown as its number alone.
    static readonly Dictionary<uint, string> HResults = new()
    {
        [0x80004005] = "E_FAIL", [0x8000FFFF] = "E_UNEXPECTED", [0x80070057] = "E_INVALIDARG", [0x80004002] = "E_NOINTERFACE",
        [0x80004003] = "E_POINTER", [0x8007000E] = "E_OUTOFMEMORY", [0x80070005] = "E_ACCESSDENIED", [0x8001010E] = "RPC_E_WRONG_THREAD",
        [0x80010108] = "RPC_E_DISCONNECTED", [0x88000FA8] = "LAYOUT_CYCLE", [0x802B000A] = "E_XAMLPARSEFAILED",
        [0x80131509] = "COR_E_INVALIDOPERATION", [0x80131500] = "COR_E_EXCEPTION",
    };

    // users, machines: the reporters' names the worker was given, masked wherever they appear (Eng ruling m242).
    public static (string Title, string Header) Of(FeedbackPrivateRecord record, IReadOnlyCollection<string>? users = null, IReadOnlyCollection<string>? machines = null)
    {
        // A summary never stops the sweep: anything the reader cannot decode makes the report "unreadable", and its record is kept.
        // Masking that fails is different: it throws FeedbackRedactionException, which nothing catches, so nothing is posted.
        try { return Summarize(record, users ?? [], machines ?? []); }
        catch (InvalidOperationException) { return Unreadable("unreadable"); }
    }

    // Test seam: makes the masking throw, as a sanitizer that cannot run would.
    internal static readonly AsyncLocal<bool> FailMasking = new();

    static string Masked(string note, IReadOnlyCollection<string> users, IReadOnlyCollection<string> machines)
    {
        try
        {
            if (FailMasking.Value) { throw new InvalidOperationException("test"); }
            return AgentBridge.Host.Core.Diagnostics.PublicFeedbackCheck.Mask(note.Length > MaxNoteChars ? note[..MaxNoteChars] + "…" : note, users, machines);
        }
        catch (Exception e) { throw new FeedbackRedactionException(e.GetType().Name); }
    }

    static (string Title, string Header) Unreadable(string why) =>
        ($"[feedback] unreadable report ({why})", $"**What:** a report the inbox could not read (`{why}`); the comments below hold what was received.");

    static (string Title, string Header) Summarize(FeedbackPrivateRecord record, IReadOnlyCollection<string> users, IReadOnlyCollection<string> machines)
    {
        JsonElement root = default;
        var parsed = false;
        if (record.PrivateContent is { } content)
        {
            try { using var doc = JsonDocument.Parse(content); root = doc.RootElement.Clone(); parsed = root.ValueKind == JsonValueKind.Object; }
            catch (JsonException) { }
        }
        if (!parsed)
        {
            return Unreadable(record.UnclassifiedReason is { } reason && CodePattern().IsMatch(reason) ? reason : "unreadable");
        }
        var reported = Time(root, "createdAt");
        var lines = new List<string>();
        string kind, version, detail = "", at = "";
        IReadOnlyList<string>? frames = null;
        if (root.TryGetProperty("recovery", out var r) && r.ValueKind == JsonValueKind.Object)
        {
            kind = Text(r, "Stage") is "crash" or "hang" or "unclean-exit" or "clean-exit" ? Text(r, "Stage")! : "unknown";
            version = Version(Text(r, "Version"));
            var exception = Text(r, "ExceptionType") is { } type && TypePattern().IsMatch(type) ? type : null;
            var hresult = r.TryGetProperty("HResult", out var h) && h.ValueKind == JsonValueKind.Number && h.TryGetInt32(out var code)
                ? unchecked((uint)code) : (uint?)null;
            lines.Add($"**What:** {kind switch { "crash" => "the app crashed", "hang" => "the app stopped responding", "unclean-exit" => "the app did not close cleanly", "clean-exit" => "the app closed normally", _ => "a previous app run ended" }} (reported when it next started)");
            lines.Add($"**App version:** `{version}`");
            lines.Add($"**Run started:** {Show(Time(r, "StartedAt"))}");
            lines.Add($"**Reported:** {Show(reported)}");
            lines.Add($"**Exception:** {(exception is null ? "none recorded" : $"`{exception}`")}");
            if (hresult is { } hr) { lines.Add($"**HResult:** `0x{hr:X8}`{(HResults.TryGetValue(hr, out var name) ? $" ({name})" : "")}"); }
            if (kind == "hang") { lines.Add($"**Hang seen:** {Show(Time(r, "HangAt"))}"); }
            if (r.TryGetProperty("UncleanExits", out var u) && u.ValueKind == JsonValueKind.Number && u.TryGetInt32(out var exits))
            { lines.Add($"**Unclean exits of this version on this profile:** {exits}"); }
            detail = exception is { } shown ? " · " + shown[(shown.LastIndexOf('.') + 1)..] + (hresult is { } hr2 ? $" 0x{hr2:X8}" : "")
                : hresult is { } hr3 ? $" · 0x{hr3:X8}" : "";
            // #7765: the app's own methods the crash passed through. Two crashes of one type and code used to read the same here,
            // with the one thing that tells them apart a page down in the record. The first named method goes in the title when
            // it is plain letters; the list goes under the bullets, fenced.
            if (r.TryGetProperty("Frames", out var listed))
            {
                frames = Frames(listed);
                lines.Add(frames is null ? "**Frames:** present but not in the shape the app sends; see the record"
                    : $"**Frames:** {frames.Count(f => f[0] != '[')} of the app's own methods, listed below");
                if (frames?.FirstOrDefault(f => f[0] != '[') is { } first && TitleFramePattern().Match(first) is { Success: true } method) { at = " · at " + method.Groups[1].Value; }
            }
        }
        else
        {
            kind = "feedback";
            version = Version(root.TryGetProperty("versions", out var v) && v.ValueKind == JsonValueKind.Object ? Text(v, "app") : null);
            lines.Add("**What:** someone sent feedback from the app");
            lines.Add($"**App version:** `{version}`");
            var os = v.ValueKind == JsonValueKind.Object ? Text(v, "os") : null;
            lines.Add($"**OS:** {(os is not null && OsPattern().IsMatch(os) ? $"`{os}`" : "unknown")}");
            lines.Add($"**Reported:** {Show(reported)}");
            if (root.TryGetProperty("crashes", out var c) && c.ValueKind == JsonValueKind.Array) { lines.Add($"**Crash records attached:** {c.GetArrayLength()}"); }
        }
        var note = Text(root, "note");
        var body = string.Join("\n", lines.Select(line => "- " + line)) + "\n\n"
            + (frames is null ? "" : "**Frames** (outermost first; `[external]` is code that is not the app's, `[app]` a method of the app's whose name is not sent):\n\n" + Fenced(string.Join("\n", frames), MaxFrames * (MaxFrameChars + 1)) + "\n\n")
            + (string.IsNullOrWhiteSpace(note) ? "**Note:** none" : "**Note** (paths, names, emails, addresses, ids and secrets masked):\n\n" + Fenced(Masked(note, users, machines), MaxNoteChars))
            + "\n\nThe full record is in the comments below.";
        var when = reported is { } stamp ? " · " + stamp.ToString("yyyy-MM-dd HH:mm'Z'", CultureInfo.InvariantCulture) : "";
        // The known names are masked across everything rendered, not only the note (Eng ruling m242).
        try
        {
            // GitHub refuses an issue whose title is over 256 characters, which would leave the report unfiled: the method is dropped first.
            var title = PublicFeedbackCheck.MaskNames($"[{kind}] {version}{when}{detail}{at}", users, machines);
            if (title.Length > MaxTitle) { title = PublicFeedbackCheck.MaskNames($"[{kind}] {version}{when}{detail}", users, machines); }
            // Masking a name can lengthen the title (a short machine name becomes <machine>), so whatever was chosen is capped last.
            if (title.Length > MaxTitle)
            {
                var keep = MaxTitle - 1;
                if (char.IsHighSurrogate(title[keep - 1])) { keep--; }
                title = title[..keep] + "…";
            }
            return (title, PublicFeedbackCheck.MaskNames(body, users, machines));
        }
        catch (Exception e) { throw new FeedbackRedactionException(e.GetType().Name); }
    }

    // A string the JSON reader cannot decode (an escaped lone surrogate) is no value, never an error that stops the sweep.
    static string? Text(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) { return null; }
        try { return v.GetString(); }
        catch (InvalidOperationException) { return null; }
    }

    static DateTimeOffset? Time(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) { return null; }
        try { return v.TryGetDateTimeOffset(out var t) ? t.ToUniversalTime() : null; }
        catch (InvalidOperationException) { return null; }
    }

    static string Version(string? value) => value is not null && VersionPattern().IsMatch(value) ? value : "unknown";

    // The bundle's Frames exactly as the app writes them (CrashFrames.Kept): at most 20 strings, each "[external]", "[app]" or
    // one of our own type-and-method names in the journal's identifier grammar. Checked again here, by grammar, because the
    // inbox trusts nothing a sender wrote: one entry out of shape and none is shown.
    const int MaxFrames = 20;
    const int MaxFrameChars = 400;
    internal const int MaxTitle = 256;
    static IReadOnlyList<string>? Frames(JsonElement listed)
    {
        if (listed.ValueKind != JsonValueKind.Array || listed.GetArrayLength() is 0 or > MaxFrames) { return null; }
        var frames = new List<string>();
        foreach (var entry in listed.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String) { return null; }
            string? name;
            try { name = entry.GetString(); }
            catch (InvalidOperationException) { return null; }
            if (name is not ("[external]" or "[app]") && (name is not { Length: > 0 and <= MaxFrameChars } || !FramePattern().IsMatch(name))) { return null; }
            frames.Add(name);
        }
        return frames;
    }

    // UTC, and the owner's Pacific time when the machine knows the zone.
    static string Show(DateTimeOffset? at)
    {
        if (at is not { } t) { return "unknown"; }
        var utc = t.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        foreach (var id in new[] { "America/Los_Angeles", "Pacific Standard Time" })
        {
            if (TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone))
            { return $"{utc} ({TimeZoneInfo.ConvertTime(t, zone).ToString("MMM d, h:mm tt", CultureInfo.InvariantCulture)} PT)"; }
        }
        return utc;
    }

    // A fenced code block whose fence is longer than any backtick run in the note, so nothing in it renders, links, mentions anyone
    // or closes the block early. Control characters other than line breaks are dropped. max: the note's limit, or for the frames
    // one that holds every list Frames accepts, so a long list is never cut (#8430).
    static string Fenced(string note, int max)
    {
        var text = new StringBuilder();
        foreach (var c in note.Length > max ? note[..max] + "…" : note)
        {
            if (c == '\n') { text.Append('\n'); }
            else if (!char.IsControl(c)) { text.Append(c); }
        }
        var longest = BackticksPattern().Matches(text.ToString()).Select(m => m.Length).DefaultIfEmpty(0).Max();
        var fence = new string('`', Math.Max(3, longest + 1));
        return $"{fence}text\n{text}\n{fence}";
    }

    [GeneratedRegex("`+", RegexOptions.CultureInvariant)]
    private static partial Regex BackticksPattern();

    [GeneratedRegex(@"\A\d{1,9}(\.\d{1,9}){1,3}([-+][0-9A-Za-z.]{1,32})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();
    [GeneratedRegex(@"\A(System|Microsoft|AgentBridge)(\.[A-Za-z_][A-Za-z0-9_]{0,63}){1,8}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TypePattern();
    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,47}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();
    // As CrashFrames.NamePattern in the app: our namespaces only, no space, slash, backslash, colon, quote or backtick; and each
    // segment an identifier, so none starts with a digit (#8430).
    [GeneratedRegex(@"\AAgentBridge(\.[A-Za-z_<>|$][A-Za-z0-9_<>|$]*)+(\.\.c?ctor)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex FramePattern();
    // The last type and method of a frame, for the title, only when both are plain: a compiler-made name (a lambda, an
    // async state machine) is left to the list.
    [GeneratedRegex(@"\.([A-Za-z][A-Za-z0-9_]{0,63}\.[A-Za-z][A-Za-z0-9_]{0,63})\z", RegexOptions.CultureInvariant)]
    private static partial Regex TitleFramePattern();
    [GeneratedRegex(@"\A(Microsoft )?(Windows|macOS|Linux|iOS|Android)( [0-9][0-9.]{0,30})?( (x64|arm64|x86|arm))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex OsPattern();
}

// The note could not be masked: the worker posts nothing for the report and keeps it in storage (Eng ruling m242, fail closed).
public sealed class FeedbackRedactionException(string cause) : Exception($"The feedback note could not be masked ({cause}).")
{
}
