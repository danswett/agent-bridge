namespace AgentBridge.App.Core;

public static class InstallationFiles
{
    public const string Unknown = "Windows file holders could not be checked";
    public static readonly TimeSpan ReleaseWait = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan RetryScanWait = TimeSpan.FromSeconds(5);
    public static readonly string TimedOut = TimeoutDetail(ReleaseWait);
    static string TimeoutDetail(TimeSpan timeout) => $"the Windows installation file check (Restart Manager) timed out after {timeout.TotalSeconds:0} s; no file holder was confirmed";

    public static IReadOnlyList<string> LockedImages(string folder)
    {
        var locked = new List<string>();
        // Every file, not only .exe/.dll: an outside holder of a resource such as resources.pri
        // blocks the install just the same (#3099).
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            try { using var check = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException e) when (IsSharingViolation(e)) { locked.Add(file); }
            catch (UnauthorizedAccessException) { locked.Add(file); }
        }
        return locked;
    }

    // Windows reports a held file as ERROR_SHARING_VIOLATION or ERROR_LOCK_VIOLATION. .NET on Unix
    // emulates FileShare.None with flock and reports a conflict as the raw errno EWOULDBLOCK
    // (11 on Linux, 35 on macOS); missing it threw instead of reporting the lock (#2884 CI).
    static bool IsSharingViolation(IOException e) => OperatingSystem.IsWindows()
        ? (e.HResult & 0xffff) is 32 or 33
        : e.HResult == (OperatingSystem.IsLinux() ? 11 : 35);

    public sealed class Budget(TimeProvider time)
    {
        public TimeProvider Time { get; } = time;
        public long Began { get; } = time.GetTimestamp();
        TimeSpan excluded;
        public TimeSpan Elapsed => Time.GetElapsedTime(Began) - excluded;
        public TimeSpan Remaining => ReleaseWait - Elapsed;
        public void ExcludeSince(long timestamp) => excluded += Time.GetElapsedTime(timestamp);
        internal Func<IReadOnlyList<string>>? LockedFiles { get; set; }
        Func<CancellationToken, string?>? clearProbe;
        HashSet<string>? clearFiles;
        string? confirmed;
        public async Task<string?> ProbeOnceAsync(Func<CancellationToken, string?>? probe, CancellationToken cancellation, bool fresh = false, TimeSpan? timeout = null)
        {
            if (probe is null) { return null; }
            // A clear scan serves the duplicate check right after the wait, not a deadline; a changed
            // lock footprint invalidates it. The last gate before stop and handoff scans fresh: an
            // outside holder of an image the app already holds changes no file name (#2884 review).
            using var deadline = new CancellationTokenSource(timeout ?? ReleaseWait, Time);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, deadline.Token);
            var token = stop.Token;
            try
            {
                return await Task.Run(() =>
                {
                    var files = LockedFiles?.Invoke();
                    // Without a footprint (no LockedFiles) nothing could invalidate a clear scan: none is reused.
                    if (!fresh && clearProbe == probe && files is not null && clearFiles?.SetEquals(files) == true) { return null; }
                    var held = probe(token);
                    token.ThrowIfCancellationRequested();
                    clearProbe = held is null ? probe : null;
                    clearFiles = held is null && files is not null ? new(files, StringComparer.OrdinalIgnoreCase) : null;
                    return held;
                }, token).WaitAsync(token).ConfigureAwait(false);   // startup waits on this from the UI thread
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellation.IsCancellationRequested) { return TimeoutDetail(timeout ?? ReleaseWait); }
        }

        internal async Task<string?> ProbeForInstallAsync(Func<CancellationToken, string?>? probe, CancellationToken cancellation,
            bool fresh = false, Action<string>? log = null, Action<string>? waiting = null)
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                cancellation.ThrowIfCancellationRequested();
                var timeout = attempt == 0 ? ReleaseWait : RetryScanWait;
                var timedOut = TimeoutDetail(timeout);
                string? held;
                try { held = await ProbeOnceAsync(probe, cancellation, fresh, timeout); }
                catch (TimeoutException) { held = timedOut; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    log?.Invoke($"installation file holders could not be checked: {e.Message}");
                    held = Unknown;
                }
                if (held is null || (!string.IsNullOrWhiteSpace(held) && held != Unknown && held != TimedOut && held != timedOut))
                {
                    confirmed = held;
                    return held;
                }
                clearProbe = null;
                clearFiles = null;
                log?.Invoke($"installation file check inconclusive (attempt {attempt + 1}/3): {held}");
                waiting?.Invoke(Unknown);
                if (attempt < 2) { await Task.Delay(TimeSpan.FromSeconds(1), Time, cancellation); }
            }
            cancellation.ThrowIfCancellationRequested();
            // An inconclusive rescan cannot release a holder already confirmed in this attempt.
            if (confirmed is not null) { return confirmed; }
            log?.Invoke("installation file check inconclusive after 3 attempts; no file holder was confirmed; proceeding with install");
            return null;
        }
    }

    public static async Task<string?> AwaitReleaseAsync(Func<CancellationToken, string?>? probe, TimeProvider time,
        CancellationToken cancellation, Action<string>? waiting = null, Action<string>? log = null, Budget? budget = null)
    {
        if (probe is null) { return null; }
        budget ??= new Budget(time);
        time = budget.Time;
        if (budget.Remaining <= TimeSpan.Zero) { return await budget.ProbeForInstallAsync(probe, cancellation, log: log, waiting: waiting); }
        var delay = TimeSpan.FromSeconds(1);
        var last = Unknown;
        while (budget.Elapsed < ReleaseWait)
        {
            var held = await budget.ProbeForInstallAsync(probe, cancellation, log: log, waiting: waiting);
            if (held is null) { return null; }
            last = held;
            waiting?.Invoke(last);
            var left = budget.Remaining;
            if (left <= TimeSpan.Zero) { break; }
            await Task.Delay(delay < left ? delay : left, time, cancellation);
            delay = TimeSpan.FromSeconds(Math.Min(10, delay.TotalSeconds * 2));
        }
        return last;
    }
}
