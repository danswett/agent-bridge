using Xunit.Sdk;

internal static class FileHolderWait
{
    // Restart Manager is an external observer, not the file-open acknowledgement. Keep the
    // handle open until its observed state agrees; allow slow shared runners more time,
    // but never infer readiness from a fixed sleep.
    internal static async Task<IReadOnlyList<int>> UntilAsync(Func<IReadOnlyList<int>> sample, int pid, bool held,
        TimeProvider? time = null, Func<TimeSpan, Task>? pause = null)
    {
        time ??= TimeProvider.System;
        pause ??= delay => Task.Delay(delay, time);
        var start = time.GetTimestamp();
        IReadOnlyList<int> observed;
        do
        {
            observed = sample();
            if (observed.Contains(pid) == held) { return observed; }
            await pause(TimeSpan.FromMilliseconds(50));
        }
        while (time.GetElapsedTime(start) < TimeSpan.FromSeconds(30));
        throw new XunitException($"Restart Manager did not observe pid {pid} held={held} within 30 seconds; last holders: [{string.Join(", ", observed)}]");
    }
}
