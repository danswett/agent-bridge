using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Sdk;

public sealed class FileHolderWaitTests
{
    [Theory]
    [InlineData(true, 100)]
    [InlineData(false, 100)]
    [InlineData(true, 15000)]
    [InlineData(false, 15000)]
    public async Task Discovery_waits_for_the_native_observers_acknowledgement_of_open_and_close(bool held, int acknowledgementMilliseconds)
    {
        var clock = new FakeTimeProvider();
        var start = clock.GetUtcNow();
        var samples = 0;
        Task Pause(TimeSpan delay) { clock.Advance(delay); return Task.CompletedTask; }
        IReadOnlyList<int> Sample()
        {
            samples++;
            var acknowledged = clock.GetUtcNow() - start >= TimeSpan.FromMilliseconds(acknowledgementMilliseconds);
            return acknowledged == held ? [42, 99] : [99];
        }

        var observed = await FileHolderWait.UntilAsync(Sample, 42, held, clock, Pause);

        Assert.Equal(held, observed.Contains(42));
        Assert.Equal(1 + acknowledgementMilliseconds / 50, samples);
        Assert.Equal(TimeSpan.FromMilliseconds(acknowledgementMilliseconds), clock.GetUtcNow() - start);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unacknowledged_native_state_fails_at_its_bound_instead_of_passing_or_waiting_forever(bool held)
    {
        var clock = new FakeTimeProvider();
        var start = clock.GetUtcNow();
        Task Pause(TimeSpan delay) { clock.Advance(TimeSpan.FromSeconds(5)); return Task.CompletedTask; }
        var samples = 0;
        var failure = await Assert.ThrowsAsync<XunitException>(() => FileHolderWait.UntilAsync(
            () => { samples++; return held ? [99] : [42, 99]; }, 42, held, clock, Pause));

        Assert.Equal(6, samples);
        Assert.Equal(TimeSpan.FromSeconds(30), clock.GetUtcNow() - start);
        Assert.Equal($"Restart Manager did not observe pid 42 held={held} within 30 seconds; last holders: [{(held ? "99" : "42, 99")}]", failure.Message);
    }
}
