using AgentBridge.Host.Core;
using AgentBridge.Host.Fleet;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class FleetActivationTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "abact-" + Guid.NewGuid().ToString("N")[..8]);
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    readonly List<string> logs = [];
    static readonly DateTimeOffset Start = new(2026, 12, 1, 8, 0, 0, 123, TimeSpan.Zero);

    FleetActivations Open(int bound = FleetActivations.MaxEntries) => new(root, time, logs.Add, bound);
    string File => Path.Combine(root, FleetActivations.FileName);

    public void Dispose() { try { Directory.Delete(root, true); } catch (DirectoryNotFoundException) { } }

    [Fact]
    public void A_restarted_host_keeps_a_surviving_process_activation()
    {
        var first = Open().Get("s1", new SessionProcess(42, Start.AddTicks(7)));
        Assert.Equal(first, Open().Get("s1", new SessionProcess(42, Start.AddTicks(7))));
        Assert.Empty(logs);
    }

    [Fact]
    public void A_failed_save_hands_out_no_id_as_durable()
    {
        System.IO.File.WriteAllText(root, "not a folder");
        try
        {
            var store = Open();
            Assert.ThrowsAny<IOException>(() => store.Get("s1", new SessionProcess(42, Start)));
            Assert.ThrowsAny<IOException>(() => store.Get("s1", new SessionProcess(42, Start)));
            Assert.Equal(0, store.Count);
        }
        finally { System.IO.File.Delete(root); }
    }
    [Fact]
    public void A_new_process_gets_a_new_activation_that_then_survives()
    {
        var store = Open();
        var first = store.Get("s1", new SessionProcess(42, Start));
        var restarted = store.Get("s1", new SessionProcess(42, Start.AddSeconds(2)));
        var otherPid = store.Get("s1", new SessionProcess(43, Start.AddSeconds(2)));
        Assert.Equal(3, new[] { first, restarted, otherPid }.Distinct().Count());
        Assert.Equal(otherPid, Open().Get("s1", new SessionProcess(43, Start.AddSeconds(2))));
        Assert.NotEqual(first, Open().Get("s1", new SessionProcess(42, Start)));
    }

    [Fact]
    public void An_unknown_start_keeps_one_id_per_run_and_is_never_persisted()
    {
        var store = Open();
        var certain = store.Get("s1", new SessionProcess(42, Start));
        var a = store.Get("s1", new SessionProcess(42, null));
        var b = store.Get("s1", null);
        Assert.Equal(3, new[] { certain, a, b }.Distinct().Count());
        Assert.Equal(a, store.Get("s1", new SessionProcess(42, null)));
        Assert.NotEqual(a, store.Get("s1", new SessionProcess(43, null)));
        Assert.NotEqual(b, store.Get("s1", null));
        Assert.NotEqual(a, Open().Get("s1", new SessionProcess(42, null)));
        Assert.Equal(certain, Open().Get("s1", new SessionProcess(42, Start)));
        Assert.DoesNotContain(a, System.IO.File.ReadAllText(File));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"schema":"someone-else/v1","entries":{}}""")]
    [InlineData("""{"schema":"agent-bridge.fleet-activations/v1","entries":{"s1":{"activationId":"0123456789abcdef0123456789abcdef","pid":42,"startedAt":"2026-12-01T08:00:00.1230000+00:00","mintedAt":"2027-06-01T00:00:00.0000000+00:00"}}}""")]
    [InlineData("""{"schema":"agent-bridge.fleet-activations/v1","entries":{"s1":{"activationId":"","pid":42,"startedAt":"2026-12-01T08:00:00.1230000+00:00","mintedAt":"2026-12-01T00:00:00.0000000+00:00"}}}""")]
    public void A_corrupt_foreign_or_future_file_is_ignored_and_mints_fresh(string content)
    {
        Directory.CreateDirectory(root);
        System.IO.File.WriteAllText(File, content);
        var id = Open().Get("s1", new SessionProcess(42, Start));
        Assert.NotEqual("0123456789abcdef0123456789abcdef", id);
        Assert.Equal(FleetActivations.FileName + " was not usable; every session gets a new activation", Assert.Single(logs));
        Assert.Equal(id, Open().Get("s1", new SessionProcess(42, Start)));
    }

    [Fact]
    public void The_bound_drops_the_oldest_and_retain_drops_absent_sessions()
    {
        var store = Open(bound: 3);
        var ids = new List<string>();
        for (var i = 0; i < 4; i++) { ids.Add(store.Get("s" + i, new SessionProcess(i + 1, Start))); time.Advance(TimeSpan.FromSeconds(1)); }
        var reopened = Open(bound: 3);
        Assert.NotEqual(ids[0], reopened.Get("s0", new SessionProcess(1, Start)));
        Assert.Equal(ids[3], reopened.Get("s3", new SessionProcess(4, Start)));
        reopened.Retain(new HashSet<string> { "s3" });
        Assert.Equal(1, Open().Count);
        Assert.Equal(ids[3], Open().Get("s3", new SessionProcess(4, Start)));
        var unsure = Enumerable.Range(1, 4).Select(i => store.Get("u" + i, new SessionProcess(i, null))).ToList();
        Assert.Equal(unsure[3], store.Get("u4", new SessionProcess(4, null)));
        Assert.NotEqual(unsure[0], store.Get("u1", new SessionProcess(1, null)));
    }

    [Fact]
    public void Ids_are_unique_and_opaque()
    {
        var store = Open();
        var ids = Enumerable.Range(1, 200).Select(i => store.Get("session-" + i, new SessionProcess(i, Start))).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.All(ids, id => Assert.Matches("^[0-9a-f]{32}$", id));
        Assert.All(ids, id => Assert.DoesNotContain("session", id));
    }
}
