using System.Text;
using AgentBridge.App.Core.Feedback;
using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// #742: a host crash the app has not offered before, as a previous run for the same recovery path as the app's own: its
// release, its exception type (the report's allowlist decides what is kept) and Component "host", nothing else.
// Each record is offered once, remembered by its id (journal seq and time, Eng m92), never by a time watermark.
public static class HostCrashOffer
{
    public const string Component = "host";
    // The host keeps at most HostCrashes.Max records; this many ids is ample, and keeps the file small.
    public const int MaxRemembered = 16;

    public static string Id(long seq, DateTimeOffset atUtc) =>
        $"{seq}@{atUtc.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture)}";

    public static (PreviousRun Run, string Id, IReadOnlyList<string> Incident)? Newest(HostCrashesResult crashes, IReadOnlySet<string> offered)
    {
        var failures = new List<JournalEntry>();
        foreach (var record in crashes.Records)
        {
            if (JournalCodec.TryReadFromAnotherProcess(Encoding.UTF8.GetBytes(record.GetRawText()), out var entry)
                && entry.Kind is JournalKind.UnhandledException or JournalKind.HostStopped && entry.Outcome == JournalOutcome.Failed) { failures.Add(entry); }
        }
        foreach (var entry in failures)
        {
            var id = Id(entry.Seq, entry.AtUtc);
            if (offered.Contains(id)) { continue; }
            // One failure can be journaled twice (the serve loop's failed HostStopped, then the unhandled exception):
            // records this close are one incident, all marked offered together.
            var incident = failures.Where(f => (f.AtUtc - entry.AtUtc).Duration() <= SameIncident).Select(f => Id(f.Seq, f.AtUtc)).ToList();
            return (new PreviousRun(true, entry.Version, Crash: entry.Exception?.Type ?? JournalContract.Unrecognized)
            {
                Component = Component,
            }, id, incident);
        }
        return null;
    }

    public static readonly TimeSpan SameIncident = TimeSpan.FromSeconds(10);

    public static IReadOnlySet<string> OfferedIds(string file)
    {
        try { return File.ReadAllLines(file).Select(l => l.Trim()).Where(l => l.Length > 0).ToHashSet(StringComparer.Ordinal); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new HashSet<string>(); }
    }

    public static void Offered(string file, IEnumerable<string> incident)
    {
        try
        {
            var add = incident.ToList();
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var ids = (File.Exists(file) ? File.ReadAllLines(file) : []).Select(l => l.Trim()).Where(l => l.Length > 0 && !add.Contains(l)).Concat(add);
            File.WriteAllLines(file, ids.TakeLast(MaxRemembered));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

// The report of a run handed to it (a host crash), built when the dialog gathers, not read from the app's custody store.
public sealed class RunRecoverySource(PreviousRun run, TimeProvider? clock = null) : IFeedbackBundleSource
{
    public Task<FeedbackGatherResult> GatherAsync(FeedbackRequest request, IProgress<FeedbackGatherStage>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(RecoveryFeedback.Build(run, (clock ?? TimeProvider.System).GetUtcNow()));
    }
}