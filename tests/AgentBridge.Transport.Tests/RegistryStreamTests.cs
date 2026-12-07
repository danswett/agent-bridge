using System.Text.Json;
using AgentBridge.Relay;
using Xunit;

namespace AgentBridge.Transport.Tests;

public sealed class RegistryStreamTests
{
    [Fact]
    public async Task A_baseline_captures_state_and_watermark_before_a_racing_offline_change()
    {
        var stream = new RegistryStream();
        var online = true;
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var baseline = Task.Run(() => stream.Capture((generation, revision) =>
        {
            captured.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) { throw new TimeoutException("baseline not released"); }
            return (Generation: generation, Revision: revision, Online: online);
        }));
        Task<byte[]> change;
        try
        {
            await captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var entered = Monitor.TryEnter(stream.Gate);
            if (entered) { Monitor.Exit(stream.Gate); }
            Assert.False(entered);
            change = Task.Run(() =>
            {
                lock (stream.Gate)
                {
                    online = false;
                    return stream.Changed(new { t = "registry-changed", machine = "box", online }, new());
                }
            });
        }
        finally { release.Set(); }
        var before = await baseline.WaitAsync(TimeSpan.FromSeconds(10));
        using var delta = JsonDocument.Parse(await change.WaitAsync(TimeSpan.FromSeconds(10)));
        var after = stream.Capture((generation, revision) => (Generation: generation, Revision: revision, Online: online));
        Assert.True(before.Online);
        Assert.Equal(0, before.Revision);
        Assert.False(after.Online);
        Assert.Equal(1, after.Revision);
        Assert.Equal(before.Generation, after.Generation);
        Assert.Equal(after.Generation, delta.RootElement.GetProperty("generation").GetString());
        Assert.Equal(after.Revision, delta.RootElement.GetProperty("revision").GetInt64());
    }

    [Fact]
    public void Replacing_stream_state_does_not_reuse_the_old_generations_watermark()
    {
        var old = new RegistryStream();
        old.Changed(new { t = "registry-changed", machine = "box", removed = true }, new());
        var before = old.Capture((generation, revision) => (Generation: generation, Revision: revision));
        var after = new RegistryStream().Capture((generation, revision) => (Generation: generation, Revision: revision));
        Assert.Equal(1, before.Revision);
        Assert.Equal(0, after.Revision);
        Assert.NotEqual(before.Generation, after.Generation);
    }
}
