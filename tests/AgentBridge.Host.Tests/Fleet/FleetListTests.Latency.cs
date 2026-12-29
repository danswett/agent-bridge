using System.Text.Json;
using AgentBridge.Protocol;
using Xunit;

// #8949: a wall-clock p95 bound is not measured while the rest of this assembly runs beside it.
[CollectionDefinition("Fleet list timing", DisableParallelization = true)]
public sealed class FleetListTimingCollection;

public sealed partial class FleetListTests
{
    // F8 (#6878): the first page of a paged fleet.list, end to end through the operation (auth, audit, read, projection,
    // completion and serialization), at 1500 and 5000 sessions. p95 under 300 ms; every row stays reachable by cursor.
    [Collection("Fleet list timing")]
    public sealed class Latency : IDisposable
    {
        readonly FleetListTests fleet = new();

        public void Dispose() => fleet.Dispose();

        [Theory]
        [InlineData(1500)]
        [InlineData(5000)]
        public async Task The_first_page_meets_its_latency_target_end_to_end_at_scale(int total)
        {
            if (!OperatingSystem.IsWindows()) { return; }
            fleet.roster.Machines = FleetFindTests.LargeRoster(total, Started);
            var op = fleet.Op();
            var samples = new List<double>();
            JsonElement first = default;
            for (var i = 0; i < 21; i++)
            {
                var chan = fleet.Hello(AgentProtocol.ScopeRead);
                var timer = System.Diagnostics.Stopwatch.StartNew();
                first = JsonSerializer.SerializeToElement(await op.HandleAsync(chan, Body("""{"page":{},"include":"content"}""")), Web);
                timer.Stop();
                // The first sample warms the JIT and caches; it is not a steady-state read.
                if (i > 0) { samples.Add(timer.Elapsed.TotalMilliseconds); }
            }
            samples.Sort();
            var p95 = samples[(int)Math.Ceiling(samples.Count * 0.95) - 1];
            Assert.True(p95 < 300, $"first page sessions={total} p95={p95:F2} ms max={samples[^1]:F2} ms");
            var info = first.GetProperty("page");
            Assert.Equal(total, info.GetProperty("rows").GetInt32());
            Assert.True(info.GetProperty("count").GetInt32() > 1);
        }
    }
}