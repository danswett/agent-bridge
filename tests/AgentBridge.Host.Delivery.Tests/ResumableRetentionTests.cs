using AgentBridge.Host.Delivery.Launch;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #6230: a host keeps a bounded number of resumable Copilot sessions, moving the rest aside.
public sealed class ResumableRetentionTests : IDisposable
{
    static readonly DateTimeOffset T0 = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    static readonly RetentionLimits Limits = new(200, TimeSpan.FromDays(14));

    readonly FakeTimeProvider time = new(T0);
    readonly List<string> log = [];
    readonly string home = Path.Combine(Path.GetTempPath(), "retention-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(home)) { Directory.Delete(home, recursive: true); }
    }

    sealed class FakeFolders(IEnumerable<ResumableFolder> folders) : IResumableFolders
    {
        public readonly List<ResumableFolder> Present = [.. folders];
        public readonly List<string> Archived = [];
        public HashSet<string> Refuse = [];

        public IReadOnlyList<ResumableFolder> List() => [.. Present];

        public bool Archive(ResumableFolder seen)
        {
            if (Refuse.Contains(seen.Id)) { return false; }
            Present.Remove(seen);
            Archived.Add(seen.Id);
            return true;
        }

        public bool Restore(string id) => false;
    }

    static ResumableFolder Old(int days, bool inUse = false) => new(Guid.NewGuid().ToString("D"), T0.AddDays(-days), inUse);

    [Fact]
    public void A_host_with_1150_sessions_prunes_to_the_cap_and_logs_each()
    {
        var fake = new FakeFolders(Enumerable.Range(0, 1150).Select(i => Old(20 + i)));
        var newest = fake.Present.OrderByDescending(f => f.LastActivity).Take(200).Select(f => f.Id).ToHashSet();

        var result = new ResumableRetention(fake, time, log.Add).Prune(Limits, _ => false);

        Assert.Equal(new RetentionResult(1150, 950, 200, 0), result);
        Assert.Equal(newest, fake.Present.Select(f => f.Id).ToHashSet());
        Assert.All(fake.Archived, id => Assert.Contains(log, l => l.Contains($"archived {id}", StringComparison.Ordinal)));
        Assert.Equal("resumable retention: 950 archived, 200 kept of 1150, 0 failed", log[^1]);
    }

    [Fact]
    public void Past_the_cap_a_session_in_use_protected_recent_or_young_is_kept()
    {
        var inUse = Old(400, inUse: true);
        var live = Old(400);
        var recent = new ResumableFolder(Guid.NewGuid().ToString("D"), T0.AddMinutes(-30), false);
        var young = Old(10);
        var stale = Old(400);
        var fake = new FakeFolders([inUse, live, recent, young, stale]);

        var result = new ResumableRetention(fake, time, log.Add).Prune(new RetentionLimits(0, TimeSpan.FromDays(14)), id => id == live.Id);

        Assert.Equal([stale.Id], fake.Archived);
        Assert.Equal(4, result.Kept);
    }

    [Fact]
    public void The_hour_window_holds_even_when_no_age_is_set()
    {
        var recent = new ResumableFolder(Guid.NewGuid().ToString("D"), T0.AddMinutes(-59), false);
        var fake = new FakeFolders([recent]);
        var retention = new ResumableRetention(fake, time, log.Add);

        Assert.Equal(0, retention.Prune(new RetentionLimits(0, TimeSpan.Zero), _ => false).Archived);
        time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, retention.Prune(new RetentionLimits(0, TimeSpan.Zero), _ => false).Archived);
    }

    [Fact]
    public void A_refused_move_is_logged_and_counted_as_kept()
    {
        var a = Old(400);
        var fake = new FakeFolders([a]) { Refuse = [a.Id] };

        var result = new ResumableRetention(fake, time, log.Add).Prune(new RetentionLimits(0, TimeSpan.FromDays(14)), _ => false);

        Assert.Equal(new RetentionResult(1, 0, 1, 1), result);
        Assert.Contains($"resumable retention: could not archive {a.Id}", log);
    }

    string Session(string id, DateTime written, params string[] files)
    {
        var dir = Path.Combine(home, "session-state", id);
        Directory.CreateDirectory(dir);
        foreach (var name in files.Append("events.jsonl"))
        {
            var path = Path.Combine(dir, name);
            File.WriteAllText(path, name.StartsWith("inuse.", StringComparison.Ordinal) ? name.Split('.')[1] : "{}");
            File.SetLastWriteTimeUtc(path, written);
        }
        Directory.SetLastWriteTimeUtc(dir, written);
        return dir;
    }

    [Fact]
    public void On_disk_a_stale_lock_is_archived_a_live_one_is_not_and_restore_brings_it_back()
    {
        var old = T0.UtcDateTime.AddDays(-30);
        string plain = Guid.NewGuid().ToString("D"), live = Guid.NewGuid().ToString("D"), stale = Guid.NewGuid().ToString("D");
        Session(plain, old);
        Session(live, old, "inuse.111.lock");
        Session(stale, old, "inuse.222.lock");
        Directory.CreateDirectory(Path.Combine(home, "session-state", "not-a-session"));
        var folders = new CopilotResumableFolders(home, pid => pid == 111);

        var result = new ResumableRetention(folders, time, log.Add).Prune(new RetentionLimits(0, TimeSpan.FromDays(14)), _ => false);

        Assert.Equal(new RetentionResult(3, 2, 1, 0), result);
        Assert.True(Directory.Exists(Path.Combine(home, "session-state", live)));
        Assert.True(Directory.Exists(Path.Combine(home, "session-state", "not-a-session")));
        Assert.True(File.Exists(Path.Combine(home, "session-state-archive", plain, "events.jsonl")));
        Assert.True(Directory.Exists(Path.Combine(home, "session-state-archive", stale)));

        Assert.True(folders.Restore(plain));
        Assert.True(File.Exists(Path.Combine(home, "session-state", plain, "events.jsonl")));
        Assert.False(Directory.Exists(Path.Combine(home, "session-state-archive", plain)));
    }

    [Fact]
    public void On_disk_a_session_written_after_it_was_listed_is_not_moved()
    {
        var id = Guid.NewGuid().ToString("D");
        var dir = Session(id, T0.UtcDateTime.AddDays(-30));
        var folders = new CopilotResumableFolders(home, _ => false);
        var seen = Assert.Single(folders.List());

        File.SetLastWriteTimeUtc(Path.Combine(dir, "events.jsonl"), T0.UtcDateTime.AddDays(-1));

        Assert.False(folders.Archive(seen));
        Assert.True(Directory.Exists(dir));
    }
}
