using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery.Launch;

// What Agency adds: its profiles, and the sessions it knows can be resumed. Both are asked of
// Agency itself, as agent-ha-bridge asks (Get-BridgeAgencyProfileList,
// Get-BridgeAgencySessionEntries), and kept for a while, since each is a process start.
public sealed class AgencyCatalog(ICommandRunner runner, TimeProvider? time = null, Action<string>? log = null)
{
    readonly TimeProvider time = time ?? TimeProvider.System;
    // A resume scan must not hold launch.options' profile lookup behind its 20 s wait.
    readonly SemaphoreSlim profilesGate = new(1, 1), sessionsGate = new(1, 1);
    static readonly TimeSpan ScanTimeout = TimeSpan.FromSeconds(20);
    // Agency rebuilds its whole catalog on every list, so a host with thousands of old session folders spent each
    // scan near or past the 20 s cap (#7471). Only the newest are asked for, as many as Copilot's own store keeps,
    // which trims the output but not the rebuild. What this mitigates is the rate: a background scan starts no sooner
    // than RescanGap after the last one ended, so a burst of sessions registering and ending cannot keep Agency
    // rebuilding back to back. Listing from Copilot's store instead of Agency is #7526.
    internal const int SessionLimit = ResumableStore.ScanLimit;
    internal static readonly TimeSpan RescanGap = TimeSpan.FromSeconds(30);
    static readonly string[] Limited = ["hub", "list-local-sessions", "--json", "--limit", SessionLimit.ToString(CultureInfo.InvariantCulture)];
    static readonly string[] Full = ["hub", "list-local-sessions", "--json"];
    readonly Action<string> log = log ?? (_ => { });
    // The newest-started scan that worked, and whether a background scan must run again.
    readonly object scanLock = new();
    (string Exe, IReadOnlyList<ResumeEntry> Entries)? scanned;
    long nextScan, publishedScan;
    bool scanning, again;
    long? backgroundEnded;
    // An Agency from before --limit, which is then listed in full.
    string? unlimited;
    (string Exe, DateTimeOffset At, IReadOnlyList<string>? Names)? profiles;
    // When a scan was last waited for with a list to answer with after it.
    (string Exe, DateTimeOffset At)? asked;

    // Safety probes must use the final launch scope, never the cached ambient catalogue.
    public Task<CommandResult> ProbeAsync(string agency, IReadOnlyList<string> arguments, string directory, CancellationToken ct) =>
        runner.RunAsync(agency, arguments, directory, TimeSpan.FromSeconds(20), ct);

    // Every profile Agency lists, or null when it could not be asked. Kept 10 minutes.
    public async Task<IReadOnlyList<string>?> ProfilesAsync(string agency, CancellationToken ct = default)
    {
        await profilesGate.WaitAsync(ct);
        try
        {
            if (profiles is { } p && p.Exe == agency && time.GetUtcNow() - p.At < TimeSpan.FromMinutes(10)) { return p.Names; }
            IReadOnlyList<string>? names = null;
            foreach (var args in new[] { new[] { "config", "profiles" }, ["config", "get", "profiles"] })
            {
                var r = await runner.RunAsync(agency, args, TimeSpan.FromSeconds(20), ct);
                if (r.Ran && !r.TimedOut && r.ExitCode == 0 && ParseProfiles(r.Output) is { } found) { names = found; break; }
            }
            // A failure is kept for a minute, not ten: Agency may have been mid-update.
            profiles = (agency, names is null ? time.GetUtcNow() - TimeSpan.FromMinutes(9) : time.GetUtcNow(), names);
            return names;
        }
        finally { profilesGate.Release(); }
    }

    // Agency's resumable sessions (`agency hub list-local-sessions --json`, can_resume only):
    // always the last good list as it is now, the one launch.options offers, so a scan that times
    // out or fails does not refuse a session just offered. Scans first unless one was waited for
    // within the last minute; a background scan since then still shows. Empty only if no scan ever
    // worked, and then the next ask scans again. Which of these are running is the caller's to check.
    public async Task<IReadOnlyList<ResumeEntry>> SessionsAsync(string agency, CancellationToken ct = default)
    {
        await sessionsGate.WaitAsync(ct);
        try
        {
            if (asked is { } a && a.Exe == agency && time.GetUtcNow() - a.At < TimeSpan.FromMinutes(1) && Held(agency) is { } kept) { return kept; }
            await ScanAsync(agency, ct);
            if (Held(agency) is not { } entries) { return []; }
            asked = (agency, time.GetUtcNow());
            return entries;
        }
        finally { sessionsGate.Release(); }
    }

    // A list that is only Agency's newest SessionLimit (it printed a next cursor), with the ids that page listed as not
    // resumable. Agency ranks by its own updated_at, which can stay at a session's start, so the caller tops a cut list
    // up from Copilot's store, ranked by transcript activity, leaving out what Agency said cannot be resumed. The cut
    // rides on the list, so the two always come from one scan, and a page of only refused sessions is still cut.
    public sealed class CutSessions(IList<ResumeEntry> entries, IReadOnlySet<string> refused) : ReadOnlyCollection<ResumeEntry>(entries)
    {
        public IReadOnlySet<string> Refused => refused;
    }

    IReadOnlyList<ResumeEntry>? Held(string agency)
    {
        lock (scanLock) { return scanned is { } s && s.Exe == agency ? s.Entries : null; }
    }

    // The last scan's sessions at once, never waiting on Agency: launch.options took 18.5 s here
    // on a cold scan against its 20 s cap (#1527). Ready is false until a scan has worked, and
    // that call starts one, so a host that has never scanned still answers with its other choices.
    public (IReadOnlyList<ResumeEntry> Entries, bool Ready) CachedSessions(string agency)
    {
        lock (scanLock)
        {
            if (scanned is { } s && s.Exe == agency) { return (s.Entries, true); }
            // A scan already running is the answer to this ask; queuing another would double the work.
            if (scanning) { return ([], false); }
        }
        Refresh(agency);
        return ([], false);
    }

    // Scans again in the background, for a data event (the host starting, a session ending or
    // registering), not a clock. One scan at a time; an event during one asks for another after.
    public void Refresh(string agency)
    {
        lock (scanLock)
        {
            if (scanning) { again = true; return; }
            scanning = true;
        }
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    long? ended;
                    lock (scanLock) { ended = backgroundEnded; }
                    if (ended is { } at && RescanGap - time.GetElapsedTime(at) is var left && left > TimeSpan.Zero) { await Task.Delay(left, time); }
                    await ScanAsync(agency, CancellationToken.None);
                }
                catch (Exception e) { log($"launch.options: sessions scan failed: {e.GetType().Name}"); }
                lock (scanLock)
                {
                    backgroundEnded = time.GetTimestamp();
                    if (again) { again = false; continue; }
                    scanning = false;
                    return;
                }
            }
        });
    }

    // Both scan paths publish here: a slower earlier scan must not resurrect dropped sessions.
    // Failed scans keep the last good list. Counts and milliseconds only in the log.
    async Task ScanAsync(string agency, CancellationToken ct)
    {
        var scan = Interlocked.Increment(ref nextScan);
        var started = time.GetTimestamp();
        bool limited;
        lock (scanLock) { limited = unlimited != agency; }
        var r = await runner.RunAsync(agency, limited ? Limited : Full, ScanTimeout, ct);
        // A usage error (exit 2) is how an Agency that has no --limit refuses it. The full list gets only what is
        // left of the one 20 s budget, so a slow refusal cannot stretch a scan a resume waits for past the cap.
        if (limited && r.Ran && !r.TimedOut && r.ExitCode == 2)
        {
            var left = ScanTimeout - time.GetElapsedTime(started);
            r = left > TimeSpan.Zero ? await runner.RunAsync(agency, Full, left, ct) : new CommandResult(true, true, -1, "");
            if (r.Ran && !r.TimedOut && r.ExitCode == 0) { lock (scanLock) { unlimited = agency; } }
        }
        var ms = (long)time.GetElapsedTime(started).TotalMilliseconds;
        IReadOnlyList<ResumeEntry>? entries = null;
        var failure = r.TimedOut ? "timed out" : "failed";
        if (r.Ran && !r.TimedOut && r.ExitCode == 0)
        {
            try { entries = ParseSessions(r.Output); }
            catch (JsonException) { failure = "returned invalid data"; }
        }
        var cached = r.TimedOut ? $"cached {Held(agency)?.Count.ToString(CultureInfo.InvariantCulture) ?? "unknown"} sessions, " : "";
        log($"launch.options: sessions scan {(entries is not null ? $"found {entries.Count}" : failure)} in {ms} ms ({cached}limit {ScanTimeout.TotalMilliseconds:0} ms)");
        if (entries is not null)
        {
            lock (scanLock)
            {
                if (scan > publishedScan)
                {
                    scanned = (agency, entries);
                    publishedScan = scan;
                }
            }
        }
    }

    // A "Profiles:" heading, then one indented name a line; anything with a colon is not a name
    // (each profile's MCPs and plugins are listed under it as "MCPs: …"). "No profiles
    // configured." has no heading, and means none.
    internal static IReadOnlyList<string>? ParseProfiles(string output)
    {
        if (output.Contains("No profiles configured", StringComparison.OrdinalIgnoreCase)) { return []; }
        var lines = output.Replace("\r", "").Split('\n');
        var at = Array.FindIndex(lines, l => l.Trim().Equals("Profiles:", StringComparison.Ordinal));
        if (at < 0) { return null; }
        var names = new List<string>();
        foreach (var line in lines.Skip(at + 1))
        {
            if (line.Trim().Length == 0) { continue; }
            if (!char.IsWhiteSpace(line[0])) { break; }
            var name = line.Trim();
            if (name.Contains(':') || names.Contains(name)) { continue; }
            names.Add(name);
        }
        return names;
    }

    internal static IReadOnlyList<ResumeEntry> ParseSessions(string output)
    {
        // Agency prints a banner and a log path before the payload.
        var start = output.IndexOf('{');
        if (start < 0) { throw new JsonException("Agency session payload is missing."); }
        using var doc = JsonDocument.Parse(output[start..]);
        var list = new List<ResumeEntry>();
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("sessions", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("Agency session list is missing or invalid.");
        }
        var refused = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) { continue; }
            var id = Str(item, "session_id");
            if (id is null || !Guid.TryParseExact(id, "D", out _)) { continue; }
            if (!item.TryGetProperty("can_resume", out var can) || can.ValueKind != JsonValueKind.True) { refused.Add(id); continue; }
            DateTimeOffset? updated = Str(item, "updated_at") is { } u && DateTimeOffset.TryParse(u, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
            list.Add(new ResumeEntry(id.ToLowerInvariant(), AgentKind.Copilot, "agency", Str(item, "summary") ?? "", Str(item, "folder"), updated));
        }
        return doc.RootElement.TryGetProperty("next_cursor", out var next) && next.ValueKind == JsonValueKind.String && next.GetString() is { Length: > 0 }
            ? new CutSessions(list, refused) : list;
    }

    static string? Str(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

// One session that could be resumed, before it is checked against what is live and approved.
public sealed record ResumeEntry(string Id, AgentKind Agent, string Launcher, string Summary, string? Folder, DateTimeOffset? Updated);
