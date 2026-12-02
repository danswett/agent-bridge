using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Sdk;

public sealed class FileHolderWaitTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Discovery_waits_for_the_native_observers_acknowledgement_of_open_and_close(bool held)
    {
        var clock = new FakeTimeProvider();
        var start = clock.GetUtcNow();
        var samples = 0;
        Task Pause(TimeSpan delay) { clock.Advance(delay); return Task.CompletedTask; }
        IReadOnlyList<int> Sample() => (++samples < 3) == held ? [99] : [42, 99];

        var observed = await FileHolderWait.UntilAsync(Sample, 42, held, clock, Pause);

        Assert.Equal(held, observed.Contains(42));
        Assert.Equal(3, samples);
        Assert.Equal(TimeSpan.FromMilliseconds(100), clock.GetUtcNow() - start);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unacknowledged_native_state_fails_at_its_bound_instead_of_passing_or_waiting_forever(bool held)
    {
        var clock = new FakeTimeProvider();
        Task Pause(TimeSpan delay) { clock.Advance(TimeSpan.FromSeconds(5)); return Task.CompletedTask; }
        var samples = 0;
        var failure = await Assert.ThrowsAsync<XunitException>(() => FileHolderWait.UntilAsync(
            () => { samples++; return held ? [] : [42]; }, 42, held, clock, Pause));

        Assert.Equal(2, samples);
        Assert.Contains("within 10 seconds", failure.Message, StringComparison.Ordinal);
    }
}
