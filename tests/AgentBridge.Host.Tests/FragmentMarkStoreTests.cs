using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #8623: a stopped handoff's occupied mark is read back after a restart, removed when dropped, and never restored once stale or unreadable.
public sealed class FragmentMarkStoreTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "handoff-marks-" + Guid.NewGuid().ToString("N")[..8]);
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero));
    readonly List<string> logs = [];

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    FragmentMarkStore Open() => new(root, time, logs.Add);
    static FragmentMark Mark(string session = "c0de0000-0000-4000-8000-000000000012") =>
        new(session, 400, new DateTimeOffset(2026, 12, 21, 7, 0, 0, TimeSpan.Zero));

    [Fact]
    public void A_mark_is_read_back_after_a_restart_and_removed_when_dropped_for_its_own_session_only()
    {
        var mark = Mark();
        Open().Save(mark);
        Assert.Equal(mark, Assert.Single(Open().All()));
        Open().Drop("another-session");
        Assert.Single(Open().All());
        Open().Drop(mark.Session);
        Assert.Empty(Open().All());
    }

    [Fact]
    public void A_stale_or_unreadable_mark_is_removed_and_never_restored()
    {
        var store = Open();
        store.Save(Mark("stale-session"));
        time.Advance(FragmentMarkStore.Kept + TimeSpan.FromMinutes(1));
        var fresh = Mark();
        store.Save(fresh);
        File.WriteAllText(Path.Combine(root, "handoff-marks", new string('a', 32) + ".json"), "{");
        Assert.Equal(fresh, Assert.Single(store.All()));
        Assert.Single(Directory.GetFiles(Path.Combine(root, "handoff-marks"), "*.json"));
        Assert.Equal(2, logs.Count(l => l.StartsWith("stopped-handoff marks: removed a mark", StringComparison.Ordinal)));
    }
}
