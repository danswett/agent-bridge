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
}
