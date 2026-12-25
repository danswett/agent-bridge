using System.Globalization;

namespace AgentBridge.App.Core;

// Short times and counts for a status line, worded as the PWA's (pwa/js/ui/time.js and
// pwa/js/usage.js), so the app and the phone read the same.
public static class Words
{
    internal const string ReadOnlyApprovals = "Approve at the machine, or through the Home Assistant card or phone notification if available, not in this app. Sessions started another way on this machine may need approval there too.";

    internal static string ReadOnlyReason(string reason) =>
        reason.Contains("delivery.readOnly", StringComparison.OrdinalIgnoreCase) ? "view-only mode is turned on in this bridge's settings"
        : reason.StartsWith("agent-ha-bridge is running for this user", StringComparison.OrdinalIgnoreCase) ? "the older bridge is running for this user"
        : reason.Equals("whether agent-ha-bridge is running for this user could not be checked; answer at the machine", StringComparison.OrdinalIgnoreCase) ? "this bridge couldn't check whether the older bridge is running"
        : reason;

    public static string Ago(DateTimeOffset at, DateTimeOffset now)
    {
        var s = (long)Math.Floor((now - at).TotalSeconds);
        return s < 10 ? "just now" : $"{Span(s)} ago";
    }

    // When Ago(at, now) next reads differently (#7700): a timer waits until then, not a second.
    public static DateTimeOffset NextChange(DateTimeOffset at, DateTimeOffset now)
    {
        var s = (long)Math.Floor((now - at).TotalSeconds);
        if (s < 10) { return at.AddSeconds(10); }
        if (s < 60) { return at.AddSeconds(s + 1); }
        var m = s / 60;
        if (m / 60 < 48) { return at.AddMinutes(m + 1); }
        return at.AddDays(m / 60 / 24 + 1);
    }

    public static string Duration(DateTimeOffset since, DateTimeOffset now) => Span(Math.Max(0, (long)Math.Floor((now - since).TotalSeconds)));

    // When Duration(since, now) next reads differently (#7700): each second under a minute, unlike Ago's "just now".
    public static DateTimeOffset NextDurationChange(DateTimeOffset since, DateTimeOffset now)
    {
        var s = (long)Math.Floor((now - since).TotalSeconds);
        if (s < 0) { return since.AddSeconds(1); }
        if (s < 60) { return since.AddSeconds(s + 1); }
        var m = s / 60;
        if (m / 60 < 48) { return since.AddMinutes(m + 1); }
        return since.AddDays(m / 60 / 24 + 1);
    }

    public static string Seconds(long s) => Span(Math.Max(0, s));

    static string Span(long s)
    {
        if (s < 60) { return $"{s}s"; }
        var m = s / 60;
        if (m < 60) { return $"{m}m"; }
        var h = m / 60;
        if (h < 48) { return $"{h}h {m % 60}m"; }
        return $"{h / 24}d";
    }

    public static string Plural(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";

    public static string? Compactions(int? n) => n is > 0 ? (n == 1 ? "compacted once" : $"compacted {n} times") : null;

    // How long a tool call took, as a stopwatch reads (ui.md §6.3, the inspector's Tools, in
    // tabular figures): "0:42", "4:02", "1:02:03".
    public static string Clock(TimeSpan took)
    {
        var s = Math.Max(0, (long)Math.Floor(took.TotalSeconds));
        return s < 3600 ? $"{s / 60}:{s % 60:00}" : $"{s / 3600}:{s / 60 % 60:00}:{s % 60:00}";
    }

    // A row's age (ui.md §6.1, the mock-ups' "now", "32m", "10h"): how long since the session
    // last changed, in its largest whole unit.
    public static string Age(DateTimeOffset at, DateTimeOffset now)
    {
        var s = Math.Max(0, (long)Math.Floor((now - at).TotalSeconds));
        if (s < 60) { return "now"; }
        var m = s / 60;
        if (m < 60) { return $"{m}m"; }
        var h = m / 60;
        return h < 48 ? $"{h}h" : $"{h / 24}d";
    }

    // When Age(at, now) next reads differently (#7700).
    public static DateTimeOffset NextAgeChange(DateTimeOffset at, DateTimeOffset now)
    {
        var s = Math.Max(0, (long)Math.Floor((now - at).TotalSeconds));
        if (s < 60) { return at.AddMinutes(1); }
        var m = s / 60;
        if (m < 60) { return at.AddMinutes(m + 1); }
        var h = m / 60;
        return h < 48 ? at.AddHours(h + 1) : at.AddDays(h / 24 + 1);
    }

    // A path or command cut in the middle to at most `most` characters, keeping its start and its
    // end, the part people tell paths apart by (#214): never broken mid-word onto another line.
    public static string Middle(string? text, int most)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= most || most < 5) { return text ?? ""; }
        var tail = (most - 1) / 2 + (most - 1) % 2;
        var head = most - 1 - tail;
        // Never half a character: a folder named with an emoji is two UTF-16 units, and a cut
        // between them drew a replacement glyph. The half is left out, a unit shorter.
        if (char.IsHighSurrogate(text[head - 1])) { head--; }
        if (char.IsLowSurrogate(text[^tail])) { tail--; }
        return $"{text[..head]}\u2026{text[^tail..]}";
    }

    // "in 25d" / "in 4h" / "in 12m"; "due" once the window has rolled over.
    public static string Until(DateTimeOffset? at, DateTimeOffset now)
    {
        if (at is not { } t) { return ""; }
        var seconds = (long)Math.Round((t - now).TotalSeconds);
        if (seconds <= 0) { return "due"; }
        if (seconds >= 86400) { return $"in {Math.Round(seconds / 86400.0)}d"; }
        if (seconds >= 3600) { return $"in {Math.Round(seconds / 3600.0)}h"; }
        return $"in {Math.Max(1, Math.Round(seconds / 60.0))}m";
    }

    // The usage card's own "ago", coarser than a session's.
    public static string ReadingAgo(DateTimeOffset at, DateTimeOffset now)
    {
        var seconds = Math.Round((now - at).TotalSeconds);
        if (seconds < 90) { return "just now"; }
        if (seconds < 3600) { return $"{Math.Round(seconds / 60)}m ago"; }
        if (seconds < 86400) { return $"{Math.Round(seconds / 3600)}h ago"; }
        return $"{Math.Round(seconds / 86400)}d ago";
    }

    // A usage window that reset after its reading was taken (#499): "Reset 12m ago · no reading since".
    public static string ResetAgo(DateTimeOffset resetAt, DateTimeOffset now) => $"Reset {ReadingAgo(resetAt, now)} · no reading since";

    // The same for a screen reader, as one sentence: "Claude · max, Session (5h): reset 12 minutes ago, no reading since."
    public static string ResetSentence(string agent, string account, string window, DateTimeOffset resetAt, DateTimeOffset now)
    {
        var minutes = Math.Max(0, Math.Round((now - resetAt).TotalMinutes));
        var (n, unit) = minutes >= 1440 ? (Math.Round(minutes / 1440), "day") : minutes >= 60 ? (Math.Round(minutes / 60), "hour") : (minutes, "minute");
        var who = string.Join(" · ", new[] { agent, account }.Where(s => !string.IsNullOrEmpty(s)));
        return $"{who}, {window}: reset {n} {unit}{(n == 1 ? "" : "s")} ago, no reading since.";
    }

    public static string Amount(double? value) => value is { } v && double.IsFinite(v) ? Math.Round(v).ToString("#,0", CultureInfo.GetCultureInfo("en-US")) : "";

    public static string Size(long n) => n < 1024 ? $"{n} bytes" : n < 1024 * 1024 ? $"{Math.Round(n / 1024.0)} KiB" : $"{n / (1024.0 * 1024):F1} MiB";

    public static string LastSegment(string? path)
    {
        if (string.IsNullOrEmpty(path)) { return ""; }
        var parts = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 ? parts[^1] : "";
    }

    // A sentence ends with its stop: a reason from the host may or may not have one.
    public static string Sentence(string? s) => string.IsNullOrEmpty(s) || ".!?".Contains(s[^1]) ? s ?? "" : s + ".";
}
