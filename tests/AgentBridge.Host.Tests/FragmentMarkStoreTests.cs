using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using Xunit;

// #8623: a fragment mark is read back after a restart, removed when dropped, and an unreadable one is removed, never restored.
public sealed class FragmentMarkStoreTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "fragment-marks-" + Guid.NewGuid().ToString("N")[..8]);
    readonly List<string> logs = [];

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    FragmentMarkStore Open() => new(root, logs.Add);

    [Fact]
    public void A_kept_mark_is_read_back_after_a_restart_and_an_unreadable_one_is_removed()
    {
        var mark = new FragmentMark("99999999-9999-4999-8999-999999999995", 100, new DateTimeOffset(2026, 12, 16, 11, 0, 0, TimeSpan.Zero));
        Open().Save(mark);
        File.WriteAllBytes(Path.Combine(root, "fragment-marks", "0123456789abcdef0123456789abcdef.json"), [1, 2, 3]);
        Assert.Equal(mark, Assert.Single(Open().All()));
        Assert.Single(Directory.GetFiles(Path.Combine(root, "fragment-marks"), "*.json"));
        Assert.Single(logs);
        Open().Drop(mark.Session);
        Assert.Empty(Open().All());
    }

    // A kept mark whose start time is past what a DateTimeOffset holds is removed like any unreadable one, and the others still come back.
    [Theory]
    [InlineData(long.MaxValue)]
    [InlineData(3155378976000000000L)]
    public void A_kept_mark_with_out_of_range_ticks_is_removed_and_the_rest_are_read_back(long ticks)
    {
        var mark = new FragmentMark("99999999-9999-4999-8999-999999999995", 100, new DateTimeOffset(2026, 12, 16, 11, 0, 0, TimeSpan.Zero));
        Open().Save(mark);
        const string bad = "99999999-9999-4999-8999-999999999996";
        var name = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(bad)))[..32] + ".json";
        File.WriteAllText(Path.Combine(root, "fragment-marks", name), $$"""{"Session":"{{bad}}","ProcessId":200,"ProcessStarted":{{ticks}}}""");
        Assert.Equal(mark, Assert.Single(Open().All()));
        Assert.Single(Directory.GetFiles(Path.Combine(root, "fragment-marks"), "*.json"));
        Assert.Single(logs);
    }
}
