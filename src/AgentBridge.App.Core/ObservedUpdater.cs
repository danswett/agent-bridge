using AgentBridge.Host.Core.Updates;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// The app's one updater, as everything that uses it shares it: Settings' Check and Restart to
// update, and the background updates (AutoUpdater), which tell the account's other
// devices what it is doing (#51). Each of them goes through here, so a check or download made from
// Settings is reported as one the AutoUpdater made would be: what the last check found (kept when
// its download fails, so a release that is there is not reported as nothing newer), when, and
// the download's progress.
public sealed class ObservedUpdater(IUpdater inner, TimeProvider? time = null) : IUpdater
{
    readonly TimeProvider time = time ?? TimeProvider.System;
    // One download at a time: Velopack's takes a global update lock and fails, rather than waits,
    // when another holds it, so Settings' and the automatic one's overlapping made the second fail
    // (reported to every device as a failed update).
    readonly SemaphoreSlim downloading = new(1, 1);
    // One check at a time, so what it found and when the feed was last asked (DiscoveredAt) are
    // read together: overlapping, Settings' and the automatic one's could give one's older answer,
    // from the machine's shared copy, the other's fresh fetch time (Copilot on #709, r4487867309).
    readonly SemaphoreSlim checking = new(1, 1);
    // Which release's download last failed, when, and how many times in a row: not tried again
    // until RetryAt, except for one explicit Install retry. Checks and background work keep
    // the hold, including a download waiting above.
    (string? Release, DateTimeOffset At, int Times)? failed;
    int checks;
    int downloads;
    // Installs claimed, from the choice of a release to the end of its install (Applying).
    int applying;
    // A check was put off because a download or an install was under way (Busy): asked again once it has ended.
    volatile bool deferred;

    // The wait after a release's first failed download, doubled after each further one in a row
    // up to DownloadAgainAtMost (#516): a download that keeps failing (a feed out of reach, a disk
    // full) is retried in the background, more and more rarely, and never ends the app.
    public static readonly TimeSpan DownloadAgainAfter = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan DownloadAgainAtMost = TimeSpan.FromHours(4);

    public static TimeSpan HoldAfter(int times)
    {
        var hold = DownloadAgainAfter * Math.Pow(2, Math.Clamp(times - 1, 0, 16));
        return hold < DownloadAgainAtMost ? hold : DownloadAgainAtMost;
    }

    // A download or an install under way completes: a check made meanwhile (Settings', or a tick's) would find a
    // newer release and drop the package being fetched or applied, as VelopackUpdater's check does, and the install
    // would abort. It answers with what was found, is asked again afterwards (CheckDeferred), and the newer release
    // is picked up then.
    bool Busy => Volatile.Read(ref downloads) > 0 || Volatile.Read(ref applying) > 0;

    // Whether a check was put off for that, and not asked again since.
    public bool CheckDeferred => deferred;

    // When the release the last check found may be downloaded again after its download failed;
    // null when it has not failed (or another release has been found since).
    public DateTimeOffset? RetryAt => failed is { } f && f.Release == Found ? f.At + HoldAfter(f.Times) : null;

    // Raised whenever anything below changes, on the thread that changed it.
    public event Action? Changed;

    // The release the last check found, null when it found nothing newer (or none has finished).
    string? found;
    public string? Found { get => Offered(found); private set => found = value; }
    public DateTimeOffset? CheckedAt { get; private set; }
    internal DateTimeOffset? CheckedAsOf { get; private set; }
    // As of when Found is known: the feed's own answer may be older than the check that read it,
    // from the machine's shared copy (#530), and the devices are told how old it really is.
    public DateTimeOffset? FoundAsOf { get; private set; }
    public string? CheckSource { get; private set; }
    public int? GitHubRemaining => inner.GitHubRemaining;
    public DateTimeOffset? GitHubQuotaAt => inner.GitHubQuotaAt;
    public DateTimeOffset? DiscoveredAt => inner.DiscoveredAt;
    public HaltPolicySnapshot? HaltPolicy => inner.HaltPolicy;
    public UpdatePhase Phase => Volatile.Read(ref downloads) > 0 ? UpdatePhase.Downloading : Volatile.Read(ref checks) > 0 ? UpdatePhase.Checking : UpdatePhase.Idle;
    public int? Progress { get; private set; }
    public long? Bytes { get; private set; }
    public long? Total { get; private set; }
    public bool? Downloaded => !inner.ReportsDownloadFacts ? null : Ready is not null ? true : Found is not null ? false : null;

    public string? InstalledVersion => inner.InstalledVersion;
    public string? PendingNotes => inner.PendingNotes;
    public string? Ready => Offered(inner.Ready);

    string? Offered(string? release) =>
        release is not null && HaltPolicy?.Policy?.Halted?.Contains(release, StringComparer.Ordinal) == true ? null : release;

    void RefuseHalted(string? release)
    {
        if (release is not null && Offered(release) is null)
        {
            throw new InvalidOperationException($"the update to {release} has been halted; nothing was started");
        }
    }

    public Task<string?> CheckAsync() => CheckAsync(pressed: false);
    public async Task<string?> CheckAsync(bool pressed)
    {
        Interlocked.Increment(ref checks);
        Raise();
        await checking.WaitAsync();
        try
        {
            if (Busy) { deferred = true; return Offered(this.found); }
            // Attempted, whatever comes of it: a feed that fails is asked at the next check, not at every tick.
            deferred = false;
            confirmable = false;
            var from = Bound();
            var found = await inner.CheckAsync(pressed);
            // A check that finished after its source changed answers for the old one.
            if (Bound() != from) { return Offered(found); }
            if (Found != found) { (Bytes, Total) = (null, null); }
            Found = found;
            CheckedAt = time.GetUtcNow();
            var asOf = CheckedAsOf = inner.DiscoveredAt is { } at && at < CheckedAt ? at : CheckedAt;
            // A check answered from the kept copy a probe has confirmed since keeps that confirmation.
            FoundAsOf = confirmed is { } seen && seen.Kept == inner.DiscoveredAt && seen.AsOf > asOf && seen.AsOf <= CheckedAt ? seen.AsOf : asOf;
            CheckSource = inner.CheckSource;
            confirmable = true;
            return Offered(found);
        }
        finally
        {
            checking.Release();
            Interlocked.Decrement(ref checks);
            Raise();
        }
    }

    public Task DownloadAsync(Action<int> progress) => DownloadAsync(progress, retryRelease: null);

    bool confirmable;
    internal bool CheckIncomplete => !confirmable;
    (DateTimeOffset? Kept, DateTimeOffset AsOf)? confirmed;

    // A matching probe advances display freshness, never successful-check freshness or holds (#6366).
    public async Task<ReleaseProbe?> ProbeAsync()
    {
        if (Busy || !checking.Wait(0)) { return null; }
        try
        {
            var from = Bound();
            var probe = await inner.ProbeAsync();
            if (Bound() != from) { return null; }
            if (probe is { Changed: false, CurrentAsOf: { } asOf } && confirmable && asOf > FoundAsOf && asOf <= time.GetUtcNow())
            {
                FoundAsOf = asOf;
                confirmed = (inner.DiscoveredAt, asOf);
                Raise();
            }
            return probe;
        }
        finally { checking.Release(); }
    }

    internal async Task DownloadAsync(Action<int> progress, string? retryRelease)
    {
        Interlocked.Increment(ref downloads);
        Progress ??= 0;
        Raise();
        var held = false;
        try
        {
            await downloading.WaitAsync();
            held = true;
            // An install under way applies the release ready: nothing else is fetched meanwhile.
            if (Volatile.Read(ref applying) > 0) { return; }
            // A check under way finishes first, and none starts after this (Busy): what it found is what is fetched,
            // and nothing replaces it while it downloads.
            await checking.WaitAsync();
            checking.Release();
            // Read after the queue wait: a halt may have arrived since the check.
            RefuseHalted(found);
            RefuseHalted(inner.Ready);
            var from = Source;
            var release = Found;
            if (retryRelease is not null && retryRelease != release)
            {
                throw new InvalidOperationException($"the update to {retryRelease} changed; check for updates again");
            }
            // The one waited for downloaded the release the last check found: nothing to do.
            if (inner.Ready is not null) { return; }
            (Bytes, Total) = (null, null);
            var now = time.GetUtcNow();
            if (retryRelease is null && failed is { } f && f.Release == release && now - f.At < HoldAfter(f.Times))
            {
                throw new DownloadHeldException($"downloading {release} failed {Words.Ago(f.At, now)}; trying again soon");
            }
            var reporting = true;
            var reportsDownloadFacts = inner.ReportsDownloadFacts;
            try
            {
                await inner.DownloadAsync(p =>
                {
                    var at = Math.Clamp(p, 0, 100);
                    if (Progress != at) { Progress = at; Raise(); }
                    progress(p);
                }, (bytes, total) =>
                {
                    if (!Volatile.Read(ref reporting) || !reportsDownloadFacts || Source != from || Found != release) { return; }
                    (Bytes, Total) = (bytes, total);
                    Raise();
                });
            }
            catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException) && !InternalCancellation(e))
            {
                // Held against this source only: one that changed meanwhile owes it nothing.
                if (Source == from) { failed = (release, time.GetUtcNow(), failed is { } before && before.Release == release ? before.Times + 1 : 1); }
                throw;
            }
            finally { Volatile.Write(ref reporting, false); }
            failed = null;
        }
        finally
        {
            if (held) { downloading.Release(); }
            // Settings' and the automatic one's may overlap: the progress goes with the last.
            if (Interlocked.Decrement(ref downloads) == 0) { Progress = null; (Bytes, Total) = (null, null); }
            Raise();
        }
    }

    internal static bool InternalCancellation(Exception error) =>
        error is AggregateException { InnerExceptions.Count: > 0 } aggregate ? aggregate.InnerExceptions.All(InternalCancellation)
        : error is InvalidOperationException { InnerException: { } inner } ? InternalCancellation(inner)
        : error is OperationCanceledException cancelled && error.InnerException is not TimeoutException
        && (error is not TaskCanceledException || cancelled.CancellationToken.IsCancellationRequested);

    public void ApplyAndRestart(string version, Action? handedOver = null)
    {
        RefuseHalted(version);
        inner.ApplyAndRestart(version, handedOver);
    }

    // An install claimed, from the choice of its release to its end: no check or other download replaces the package
    // meanwhile (Busy). A check already under way finishes first, so what it replaced is settled before the apply.
    // Disposed when the install has ended, applied or not; an applied one exits the app.
    public async Task<IDisposable> ApplyingAsync()
    {
        Interlocked.Increment(ref applying);
        try
        {
            Raise();
            await checking.WaitAsync();
            checking.Release();
        }
        catch
        {
            // A Changed handler that throws, or a wait cut off, must not leave the hold counted for good.
            Interlocked.Decrement(ref applying);
            throw;
        }
        return new ApplyHold(this);
    }

    sealed class ApplyHold(ObservedUpdater owner) : IDisposable
    {
        int ended;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref ended, 1) != 0) { return; }
            Interlocked.Decrement(ref owner.applying);
            owner.Raise();
        }
    }

    // Something the state reads besides the updater changed: Settings' install failing.
    public void Noted() => Raise();

    // The source changed (Include pre-releases): what the last check found was the old source's,
    // so it is no longer reported (UpdateState.available) until a check on the new one, nor is a
    // failed download of the old source's held against the new. Source names it, with the changes
    // counted here, so what others cached from a check (AutoUpdater) can be told to be the old
    // source's too, whether the app changed it or feed.txt did.
    public void SourceChanged()
    {
        changes++;
        (confirmable, confirmed, CheckedAsOf) = (false, null, null);
        Found = null;
        CheckedAt = null;
        FoundAsOf = null;
        CheckSource = null;
        failed = null;
        (Bytes, Total) = (null, null);
        Raise();
    }
    int changes;
    public string Source => $"{changes}|{Bound()}";

    // The inner updater's source as this last saw it (the feed, and Include pre-releases): when
    // feed.txt changes it, with no SourceChanged from the app, what the last check found and a
    // failed download's hold are the old feed's, so they go too. Before, a failure on feed A held
    // the same version on feed B for up to four hours.
    string? bound;
    string Bound()
    {
        var now = inner.Source;
        if (bound is not null && bound != now) { (Found, CheckedAt, FoundAsOf, CheckSource, failed, Bytes, Total, confirmable, confirmed, CheckedAsOf) = (null, null, null, null, null, null, null, false, null, null); }
        bound = now;
        return now;
    }

    void Raise() => Changed?.Invoke();
}

// A download not tried, its release's having failed a moment ago (ObservedUpdater.DownloadAgainAfter).
public sealed class DownloadHeldException(string message) : InvalidOperationException(message);
