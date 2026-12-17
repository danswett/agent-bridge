using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Host.Core;

namespace AgentBridge.Host.Fleet;

// Roster cut 7b (#6122): the agent CLI's version for a Copilot execution, from its transcript's first event, session.start's
// copilotVersion, and only when that start belongs to this execution: it began no earlier than StartSkew before the process did. A
// resumed session's start belongs to an earlier process (whose CLI may have been another version), so it is unknown: absent, never
// the original's. Read once per session and process binding; an unknown result is read again after RetryUnknown, so a transcript
// written after discovery is picked up. Anything unreadable or unexpected is unknown. Other agents have no producer yet.
public sealed partial class FleetCliVersions(string? copilotHome, TimeProvider? time = null, Func<string, (string Version, DateTimeOffset Started)?>? read = null)
{
    const int MaxCached = 1024;
    internal static readonly TimeSpan RetryUnknown = TimeSpan.FromSeconds(60), StartSkew = TimeSpan.FromMinutes(2);
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly ConcurrentDictionary<string, (SessionProcess Process, string? Version, DateTimeOffset At)> cache = new(StringComparer.Ordinal);
    readonly Func<string, (string Version, DateTimeOffset Started)?> reader = read ?? Start;

    public string? Of(string session, SessionProcess? process)
    {
        if (copilotHome is null || process is not { Id: > 0, StartedAt: { } began } bound || session.IndexOfAny(['/', '\\']) >= 0 || session is "." or "..") { return null; }
        var now = clock.GetUtcNow();
        if (cache.TryGetValue(session, out var known) && known.Process == bound && (known.Version is not null || now - known.At < RetryUnknown)) { return known.Version; }
        var version = reader(Path.Combine(copilotHome, "session-state", session, "events.jsonl")) is { } start && start.Started >= began - StartSkew ? start.Version : null;
        if (cache.Count >= MaxCached) { cache.Clear(); }
        cache[session] = (bound, version, now);
        return version;
    }

    // The first event, from no more than the transcript's first 64 KiB: a session.start object with a plain copilotVersion and its time.
    internal static (string Version, DateTimeOffset Started)? Start(string transcript)
    {
        try
        {
            using var file = new FileStream(transcript, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[64 * 1024];
            var length = file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            var end = Array.IndexOf(buffer, (byte)'\n', 0, length);
            using var first = JsonDocument.Parse(buffer.AsMemory(0, end < 0 ? length : end));
            var e = first.RootElement;
            return e.ValueKind == JsonValueKind.Object && e.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "session.start"
                && e.TryGetProperty("timestamp", out var at) && at.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(at.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var started)
                && e.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("copilotVersion", out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { } version && Plain().IsMatch(version)
                ? (version, started) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException) { return null; }
    }

    [GeneratedRegex(@"\A[0-9A-Za-z.+-]{1,40}\z")]
    private static partial Regex Plain();
}
