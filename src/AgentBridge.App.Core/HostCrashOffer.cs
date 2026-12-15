using System.Text;
using AgentBridge.App.Core.Feedback;
using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// #742: a host crash the app has not offered before, as a previous run for the same recovery path as the app's own: its
// release, its exception type (the report's allowlist decides what is kept) and Component "host", nothing else.
// The newest offered is remembered by its time, so each is offered once.
public static class HostCrashOffer
{
    public const string Component = "host";

    public static (PreviousRun Run, DateTimeOffset At)? Newest(HostCrashesResult crashes, DateTimeOffset? offeredUpTo)
    {
        foreach (var record in crashes.Records)
        {
            if (!JournalCodec.TryReadFromAnotherProcess(Encoding.UTF8.GetBytes(record.GetRawText()), out var entry)
                || entry.Kind is not (JournalKind.UnhandledException or JournalKind.HostStopped) || entry.Outcome != JournalOutcome.Failed) { continue; }
            if (entry.AtUtc <= offeredUpTo) { return null; }
            return (new PreviousRun(true, entry.Version, Crash: entry.Exception?.Type ?? JournalContract.Unrecognized)
            {
                Component = Component,
            }, entry.AtUtc);
        }
        return null;
    }

    public static DateTimeOffset? OfferedUpTo(string file)
    {
        try { return DateTimeOffset.TryParse(File.ReadAllText(file).Trim(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var at) ? at : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public static void Offered(string file, DateTimeOffset at)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, at.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture));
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