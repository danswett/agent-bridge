using System.Text;
using System.Text.Json;

namespace AgentBridge.Host;

// Launch-stream retention (Eng audit slice C2, condition 3): an expired, closed launches day goes only when no live launch
// still needs it and its gate rows are already under the agents stream's retained floor, so the gate floor never moves.
public sealed partial class AgentAuditLog
{
    // The host sets this once its session list is up: whether a launched session is live or still has its owner record.
    // Until then, and in every CLI writer, a day holding any started launch is kept.
    public Func<string, bool>? LiveSession { get; set; }
    sealed record LaunchHolds(HashSet<string> Held, string? Accounting);

    int RetainLaunches(string folder, DateTimeOffset now)
    {
        if (ReadHead(folder, true) is not { } expected) { return 0; }
        // The head already let this day go; a crash left only its file behind.
        if (expected.RetiringRoot is { } stale)
        {
            File.Delete(Path.Combine(folder, stale));
            SaveHead(folder, true, expected = expected with { RetiringRoot = null });
        }
        var files = Files(folder, true).ToArray();
        var days = files.Select(f => TryDay("agents-" + Path.GetFileName(f)[9..], out var day) ? day : default).ToArray();
        var today = now.UtcDateTime.Date;
        var earlier = days.Where(d => d < today).DefaultIfEmpty(today).Max();
        var cutoff = (earlier.AddDays(1) < today ? earlier.AddDays(1) : today).AddDays(-KeepDays);
        if (files.Length < 2 || days[0] >= today || days[0] > cutoff) { return 0; }
        if (HeadFault(folder, true) != "none" || !VerifyProfile(profile, true, log, chainOnly: true).Intact)
        { SayOnce("agent audit launch retention skipped: coverage-break or unverifiable chain"); return 0; }
        var floor = RetainedThrough(folder);
        var runs = ScanRuns(folder, now);
        var holds = ScanLaunches(files);
        var count = 0;
        for (var i = 0; i + 1 < files.Length && days[i] < today && days[i] <= cutoff; i++)
        {
            var name = Path.GetFileName(files[i]);
            if (runs.LaunchHeld.Contains(name) || batchDays.Contains(name) || holds.Held.Contains(name) || holds.Accounting == name)
            { SayOnce($"agent audit retention kept {name}: a live launch, an unresolved intent, an active run or the role accounting binding needs it"); break; }
            var removed = LastGateSequence(folder, true, files[i]);
            if (removed > floor) { SayOnce($"agent audit retention kept {name}: its gate rows are above the agents stream's retained floor"); break; }
            try { CarryLaunchRequests(folder, files[i], expected.RetiredLaunches); }
            catch (JsonException) { SayOnce($"agent audit retention kept {name}: its launch request ids could not be read"); break; }
            var next = Path.GetFileName(files[i + 1]);
            var nextHash = Hash(Encoding.UTF8.GetBytes(File.ReadLines(files[i + 1]).First()));
            expected = expected with { Root = next, RootSha256 = nextHash, RetiringRoot = name, RetiredLaunches = true,
                AdoptedPrefix = RetireAdoptedPrefix(folder, expected, name, next, nextHash, launch: true),
                RetainedThrough = Math.Max(expected.RetainedThrough, removed), Sequence = Math.Max(expected.Sequence, removed) };
            SaveHead(folder, true, expected);
            File.Delete(files[i]);
            SaveHead(folder, true, expected = expected with { RetiringRoot = null });
            count++;
        }
        if (count > 0) { Rewritten(); }
        return count;
    }

    // Days a reader still needs: an unresolved launch intent (a replay must find it), a started launch whose session may be
    // live (end-by-record and the grant lookup read it), a rotation genesis, or any row this reader does not know.
    LaunchHolds ScanLaunches(string[] files)
    {
        var held = new HashSet<string>(StringComparer.Ordinal);
        var opened = new Dictionary<Guid, string>();
        var resolved = new HashSet<Guid>();
        string? accounting = null;
        var live = LiveSession;
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            try
            {
                foreach (var raw in File.ReadLines(file).Where(l => l.Length > 0))
                {
                    using var doc = JsonDocument.Parse(raw);
                    var row = doc.RootElement;
                    if (row.ValueKind != JsonValueKind.Object || Member(row, "rotation", out _)) { held.Add(name); continue; }
                    if (!Member(row, "action", out var action)) { continue; }
                    if (action.GetString() == "fleet.role.accounting") { accounting = name; continue; }
                    if (action.GetString() != "session.launch") { held.Add(name); continue; }
                    if (!Member(row, "gate", out var gate) || gate.ValueKind == JsonValueKind.Null) { continue; }
                    if (!Member(gate, "operation", out var id) || !id.TryGetGuid(out var operation) || !Member(gate, "phase", out var phase))
                    { held.Add(name); continue; }
                    var outcome = Member(row, "outcome", out var o) ? o.GetString() : null;
                    if (phase.GetString() == "intent") { opened.TryAdd(operation, name); }
                    else if (phase.GetString() != "terminal") { held.Add(name); }
                    else if (outcome is not ("attempted" or "reserved" or "unconfirmed")) { resolved.Add(operation); }
                    if (outcome == "started" && (live is null || !Member(row, "target", out var target) || target.GetString() is not { } session || live(session)))
                    { held.Add(name); if (opened.TryGetValue(operation, out var intentDay)) { held.Add(intentDay); } }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
            { held.Add(name); }
        }
        foreach (var (operation, day) in opened) { if (!resolved.Contains(operation)) { held.Add(day); } }
        return new(held, accounting);
    }

    internal const string RetiredLaunchesName = "launches.retired";

    // Eng's C2 ruling: the idempotency window is the retention window, so a replay of a launch request whose day retention deleted
    // is refused as expired, never launched again. The day's request ids are carried here durably before the head lets it go; after
    // a crash in between, an id may be listed while its rows are still live, and the replay check finds those rows first.
    static void CarryLaunchRequests(string folder, string day, bool required)
    {
        var file = Path.Combine(folder, RetiredLaunchesName);
        // Once the head records a retirement, a missing list is lost evidence: never rebuilt as empty.
        if (required && !File.Exists(file)) { throw new IOException("the retired launch requests are missing"); }
        var ids = new SortedSet<string>(File.Exists(file) ? File.ReadLines(file).Where(l => l.Length > 0) : [], StringComparer.Ordinal);
        var before = ids.Count;
        foreach (var raw in File.ReadLines(day).Select(l => l.TrimStart('\uFEFF')).Where(l => l.Length > 0))
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && Member(doc.RootElement, "action", out var action)
                && action.GetString() == "session.launch" && Member(doc.RootElement, "request", out var request)
                && request.ValueKind == JsonValueKind.String && Guid.TryParseExact(request.GetString(), "D", out var id))
            { ids.Add(id.ToString("D")); }
        }
        if (ids.Count > before || !File.Exists(file)) { Durable(file, s => s.Write(Encoding.UTF8.GetBytes(string.Concat(ids.Select(i => i + "\n"))))); }
    }

    // Whether retention deleted launch request `id`'s day; null when the retired list cannot be read, or is gone after a retirement.
    internal bool? LaunchRetired(Guid id)
    {
        var text = id.ToString("D");
        var folder = Path.Combine(profile, FolderName);
        try { return File.ReadLines(Path.Combine(folder, RetiredLaunchesName)).Any(l => l == text); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        // Missing: nothing was retired, unless the launches head says a retirement happened.
        try { return ReadHead(folder, true)?.RetiredLaunches == true ? null : false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}
