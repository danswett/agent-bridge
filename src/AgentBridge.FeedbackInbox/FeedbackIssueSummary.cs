using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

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

    public static (string Title, string Header) Of(FeedbackPrivateRecord record)
    {
        // A summary never stops the sweep: anything the reader cannot decode makes the report "unreadable", and its record is kept.
        try { return Summarize(record); }
        catch (InvalidOperationException) { return Unreadable("unreadable"); }
    }

    static (string Title, string Header) Unreadable(string why) =>
        ($"[feedback] unreadable report ({why})", $"**What:** a report the inbox could not read (`{why}`); the comments below hold what was received.");

    static (string Title, string Header) Summarize(FeedbackPrivateRecord record)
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
        string kind, version, detail = "";
        if (root.TryGetProperty("recovery", out var r) && r.ValueKind == JsonValueKind.Object)
        {
            kind = Text(r, "Stage") is "crash" or "hang" or "unclean-exit" or "clean-exit" ? Text(r, "Stage")! : "unknown";
            version = Version(Text(r, "Version"));
            var exception = Text(r, "ExceptionType") is { } type && TypePattern().IsMatch(type) ? type : null;
            var hresult = r.TryGetProperty("HResult", out var h) && h.ValueKind == JsonValueKind.Number && h.TryGetInt32(out var code)
                ? unchecked((uint)code) : (uint?)null;
            lines.Add($"**What:** previous app run, `{kind}`");
            lines.Add($"**App version:** `{version}`");
            lines.Add($"**Run started:** {Show(Time(r, "StartedAt"))}");
            lines.Add($"**Reported:** {Show(reported)}");
            lines.Add($"**Exception:** {(exception is null ? "none recorded" : $"`{exception}`")}");
            if (hresult is { } hr) { lines.Add($"**HResult:** `0x{hr:X8}`{(HResults.TryGetValue(hr, out var name) ? $" ({name})" : "")}"); }
            if (kind == "hang") { lines.Add($"**Hang seen:** {Show(Time(r, "HangAt"))}"); }
            if (r.TryGetProperty("UncleanExits", out var u) && u.ValueKind == JsonValueKind.Number && u.TryGetInt32(out var exits))
            { lines.Add($"**Unclean exits in a row:** {exits}"); }
            detail = exception is { } shown ? " · " + shown[(shown.LastIndexOf('.') + 1)..] + (hresult is { } hr2 ? $" 0x{hr2:X8}" : "")
                : hresult is { } hr3 ? $" · 0x{hr3:X8}" : "";
        }
        else
        {
            kind = "feedback";
            version = Version(root.TryGetProperty("versions", out var v) && v.ValueKind == JsonValueKind.Object ? Text(v, "app") : null);
            lines.Add("**What:** feedback sent from the app");
            lines.Add($"**App version:** `{version}`");
            lines.Add($"**Reported:** {Show(reported)}");
            if (root.TryGetProperty("crashes", out var c) && c.ValueKind == JsonValueKind.Array) { lines.Add($"**Crash records attached:** {c.GetArrayLength()}"); }
        }
        var note = Text(root, "note");
        var body = string.Join("\n", lines.Select(line => "- " + line)) + "\n\n" + (string.IsNullOrWhiteSpace(note) ? "**Note:** none" : "**Note:**\n\n" + Fenced(note))
            + "\n\nThe full record is in the comments below.";
        var at = reported is { } when ? " · " + when.ToString("yyyy-MM-dd HH:mm'Z'", CultureInfo.InvariantCulture) : "";
        return ($"[{kind}] {version}{at}{detail}", body);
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
    // or closes the block early. Control characters other than line breaks are dropped.
    static string Fenced(string note)
    {
        var text = new StringBuilder();
        foreach (var c in note.Length > MaxNoteChars ? note[..MaxNoteChars] + "…" : note)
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

    [GeneratedRegex(@"\A[0-9A-Za-z][0-9A-Za-z.+-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();
    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_.]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TypePattern();
    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,47}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();
}
