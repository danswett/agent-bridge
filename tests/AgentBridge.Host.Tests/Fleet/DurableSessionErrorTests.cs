using AgentBridge.Host.Fleet;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class DurableSessionErrorTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "aberr-" + Guid.NewGuid().ToString("N")[..8]);
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    readonly List<string> logs = [];
    const string A = "0123456789abcdef0123456789abcdef";
    const string B = "fedcba9876543210fedcba9876543210";
    static readonly DateTimeOffset Since = new(2026, 12, 1, 8, 30, 0, 250, TimeSpan.Zero);

    DurableSessionErrors Open(int bound = DurableSessionErrors.MaxEntries) => new(root, time, logs.Add, bound);
    string File => Path.Combine(root, DurableSessionErrors.FileName);

    public void Dispose() { try { Directory.Delete(root, true); } catch (DirectoryNotFoundException) { } }

    // #6398: the generation is saved before use and stays across reopen; a missing, unusable or generation-less file gets a new one.
    [Fact]
    public void The_generation_is_saved_once_kept_on_reopen_and_new_after_a_lost_file()
    {
        var first = Open();
        Assert.False(System.IO.File.Exists(File));
        first.EnsureGeneration();
        Assert.Equal(first.Generation, Open().Generation);
        Open().Record(A, "error", "rate", "rate", Since);
        Assert.Equal(first.Generation, Open().Generation);
        System.IO.File.Delete(File);
        Assert.NotEqual(first.Generation, Open().Generation);
        System.IO.File.WriteAllText(File, "{}");
        Assert.NotEqual(first.Generation, Open().Generation);
    }

    [Fact]
    public void Error_survives_restart_and_not_a_new_activation()
    {
        var written = Open().Record(A, "error", "rate", "rate", Since);
        var read = Open().Read(A);
        Assert.Equal(written, read);
        Assert.Equal(new DurableSessionError("error", "rate", "rate", Since), read!.Error);
        Assert.True(read.Revision >= time.GetUtcNow().ToUnixTimeMilliseconds());
        Assert.Null(Open().Read(B));
        Assert.Empty(logs);
    }

    [Fact]
    public void A_clear_is_a_higher_revision_that_survives_a_restart_and_revisions_stay_monotonic()
    {
        var first = Open().Record(A, "sign-in-needed", "auth", "sign-in-needed", Since);
        var cleared = Open().Clear(A);
        Assert.Null(cleared.Error);
        Assert.True(cleared.Revision > first.Revision);
        Assert.Equal(cleared, Open().Read(A));
        var again = Open().Record(A, "not-responding", "network", "not-responding", Since.AddMinutes(1));
        Assert.True(again.Revision > cleared.Revision);
        Assert.True(Open().Clear(A).Revision > again.Revision);
    }

    [Fact]
    public void A_fence_still_rises_after_its_record_is_evicted()
    {
        var store = Open(bound: 1);
        store.Record(A, "error", "rate", "rate", Since);
        store.Clear(A);
        var third = store.Record(A, "error", "auth", "auth", Since);
        store.Record(B, "error", "rate", "rate", Since);
        Assert.Null(store.Read(A));
        Assert.True(Open(bound: 1).Clear(A).Revision > third.Revision);
    }

    [Fact]
    public void A_replaced_corrupt_file_still_hands_out_higher_revisions()
    {
        var before = Open().Record(A, "error", "rate", "rate", Since);
        System.IO.File.WriteAllText(File, "not json");
        time.Advance(TimeSpan.FromMilliseconds(1));
        var store = Open();
        Assert.Null(store.Read(A));
        Assert.True(store.Clear(A).Revision > before.Revision);
    }

    [Fact]
    public void A_burst_in_one_millisecond_stays_below_the_next_millisecond_after_a_lost_file()
    {
        var store = Open();
        var burst = new[]
        {
            store.Record(A, "error", "rate", "rate", Since).Revision,
            store.Clear(A).Revision,
            store.Record(A, "error", "quota", "quota", Since).Revision,
        };
        System.IO.File.WriteAllText(File, "not json");
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(Open().Clear(A).Revision > burst.Max());
    }

    [Fact]
    public void Omission_never_clears_and_a_repeated_error_keeps_its_since()
    {
        var store = Open();
        var first = store.Record(A, "error", "quota", "quota", Since);
        Assert.Equal(first, store.Record(A, "error", "quota", "quota", Since.AddMinutes(5)));
        store.Record(B, "error", "model", "model", Since);
        store.Retain(new HashSet<string> { A, B });
        time.Advance(TimeSpan.FromDays(30));
        Assert.Equal(first, Open().Read(A));
        Assert.Equal(Since, Open().Read(A)!.Error!.Since);
    }

    [Theory]
    [InlineData("error", "rate", "quota")]
    [InlineData("error", "rate", "other")]
    [InlineData("sign-in-needed", "auth", "auth")]
    [InlineData("crashed", "other", "other")]
    [InlineData("error", "disk", "disk")]
    [InlineData("Error", "rate", "rate")]
    public void Only_the_closed_vocabulary_with_its_deterministic_code_is_recorded(string kind, string category, string code)
    {
        var store = Open();
        Assert.Throws<ArgumentException>(() => store.Record(A, kind, category, code, Since));
        Assert.Throws<ArgumentException>(() => store.Record("not-an-activation", "error", "rate", "rate", Since));
        Assert.Throws<ArgumentException>(() => store.Record(A, "error", "rate", "rate", time.GetUtcNow().AddSeconds(1)));
        Assert.Null(store.Read(A));
        Assert.False(System.IO.File.Exists(File));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"schema":"someone-else/v1","entries":{}}""")]
    [InlineData("""{"schema":"agent-bridge.fleet-session-errors/v1","entries":{"0123456789abcdef0123456789abcdef":{"kind":"error","category":"rate","code":"rate","since":"2026-12-01T08:00:00.0000000+00:00","revision":1,"writtenAt":"2027-06-01T00:00:00.0000000+00:00"}}}""")]
    [InlineData("""{"schema":"agent-bridge.fleet-session-errors/v1","entries":{"0123456789abcdef0123456789abcdef":{"kind":"error","category":"rate","code":"quota","since":"2026-12-01T08:00:00.0000000+00:00","revision":1,"writtenAt":"2026-12-01T08:00:00.0000000+00:00"}}}""")]
    [InlineData("""{"schema":"agent-bridge.fleet-session-errors/v1","entries":{"0123456789abcdef0123456789abcdef":{"revision":0,"writtenAt":"2026-12-01T08:00:00.0000000+00:00"}}}""")]
    [InlineData("""{"schema":"agent-bridge.fleet-session-errors/v1","entries":{"0123456789abcdef0123456789abcdef":{"category":"rate","since":"2026-12-01T08:00:00.0000000+00:00","revision":1,"writtenAt":"2026-12-01T08:00:00.0000000+00:00"}}}""")]
    [InlineData("""{"schema":"agent-bridge.fleet-session-errors/v1","highWater":9223372036854775000,"entries":{}}""")]
    public void A_corrupt_foreign_or_future_file_reads_as_unknown_not_as_no_error(string content)
    {
        Directory.CreateDirectory(root);
        System.IO.File.WriteAllText(File, content);
        var store = Open();
        Assert.Null(store.Read(A));
        Assert.Equal(DurableSessionErrors.FileName + " was not usable; every activation's error is unknown", Assert.Single(logs));
        Assert.DoesNotContain("rate", logs[0]);
    }

    [Fact]
    public void The_bound_drops_the_oldest_and_retain_drops_activations_no_longer_current()
    {
        var store = Open(bound: 3);
        var ids = Enumerable.Range(0, 4).Select(i => i.ToString("x32")).ToList();
        foreach (var id in ids) { store.Record(id, "error", "network", "network", Since); time.Advance(TimeSpan.FromSeconds(1)); }
        var reopened = Open(bound: 3);
        Assert.Equal(3, reopened.Count);
        Assert.Null(reopened.Read(ids[0]));
        var cleared = reopened.Clear(ids[3]);
        reopened.Retain(new HashSet<string> { ids[3] });
        Assert.Equal(1, Open().Count);
        Assert.Null(Open().Read(ids[1]));
        Assert.Equal(cleared, Open().Read(ids[3]));
    }

    [Fact]
    public void A_failed_save_hands_out_nothing_as_durable()
    {
        System.IO.File.WriteAllText(root, "not a folder");
        try
        {
            var store = Open();
            Assert.ThrowsAny<IOException>(() => store.Record(A, "error", "other", "other", Since));
            Assert.ThrowsAny<IOException>(() => store.Clear(A));
            Assert.Null(store.Read(A));
            Assert.Equal(0, store.Count);
        }
        finally { System.IO.File.Delete(root); }
    }
}
