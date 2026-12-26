using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.Versioning;
using System.Text;
using Xunit;

namespace AgentBridge.App.Tests;

// #8466 review: the layout cycle capture stops its debug output reader on the UI thread, so stopping must not wait for
// the reader's thread. These use private object names, never the session's DBWIN ones.
public sealed class DebugOutputReaderTests
{
    const int Pid = 4242;

    [Fact]
    public async Task Stopping_does_not_wait_for_a_reader_busy_with_a_line()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var names = $"AgentBridgeTest_{Guid.NewGuid():N}";
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var reader = DebugOutputReader.TryStart(Pid, _ => { entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); }, out var why, names);
        Assert.True(reader is not null, why);
        try
        {
            Write(names, "[LayoutCycleTracing] Layout Iteration Countdown: 1.");
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)), "the reader never took the line");

            var clock = Stopwatch.StartNew();
            reader.Dispose();
            clock.Stop();

            Assert.True(clock.Elapsed < TimeSpan.FromMilliseconds(300), $"stopping waited {clock.ElapsedMilliseconds} ms for the reader");
        }
        finally
        {
            release.Set();
            reader.Dispose();
        }
        await reader.Stopped.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_stopped_reader_releases_its_names()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var names = $"AgentBridgeTest_{Guid.NewGuid():N}";
        var reader = DebugOutputReader.TryStart(Pid, _ => { }, out var why, names);
        Assert.True(reader is not null, why);
        reader.Dispose();
        await reader.Stopped.WaitAsync(TimeSpan.FromSeconds(5));

        // Its handles are closed, so the names are free for the next capture.
        var again = DebugOutputReader.TryStart(Pid, _ => { }, out why, names);
        Assert.True(again is not null, why);
        again.Dispose();
        await again.Stopped.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [SupportedOSPlatform("windows")]
    // What OutputDebugString does: wait for the buffer, write the process id and text, signal the data.
    static void Write(string names, string text)
    {
        using var ready = EventWaitHandle.OpenExisting($"{names}_BUFFER_READY");
        using var data = EventWaitHandle.OpenExisting($"{names}_DATA_READY");
        using var buffer = MemoryMappedFile.OpenExisting($"{names}_BUFFER");
        using var view = buffer.CreateViewAccessor(0, 4096);
        Assert.True(ready.WaitOne(TimeSpan.FromSeconds(5)), "the reader never offered its buffer");
        view.Write(0, Pid);
        var bytes = Encoding.Latin1.GetBytes(text + "\0");
        view.WriteArray(sizeof(int), bytes, 0, bytes.Length);
        data.Set();
    }
}
