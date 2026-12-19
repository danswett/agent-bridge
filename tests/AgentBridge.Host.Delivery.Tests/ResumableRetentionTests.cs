using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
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

    [Fact]
    public void A_dry_run_moves_nothing_and_counts_what_a_real_pass_would_move()
    {
        var folders = Enumerable.Range(0, 300).Select(i => Old(20 + i)).ToList();
        var dry = new FakeFolders(folders);

        var counted = new ResumableRetention(dry, time, log.Add).Prune(Limits with { DryRun = true }, _ => false);

        Assert.Empty(dry.Archived);
        Assert.Equal(["resumable retention: dry run, would archive 100, keep 200 of 300"], log);
        Assert.Equal(new ResumableRetention(new FakeFolders(folders), time, _ => { }).Prune(Limits, _ => false), counted);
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

    sealed class Source : ISessionSource
    {
        public IReadOnlyList<Session> Live = [];
        public DiscoveryHeld? Held { get; set; }
        // A hold that begins once the pass has read the live sessions.
        public DiscoveryHeld? HeldOnSnapshot;
        public long Revision => 0;
        public event EventHandler<SessionChange>? Changed { add { } remove { } }
        public IReadOnlyList<Session> Snapshot()
        {
            if (HeldOnSnapshot is { } held) { Held = held; }
            snapshotted = true;
            return Live;
        }
        // A session discovery finds only after the pass read the live sessions (resumed meanwhile, with no inuse lock).
        public Session? SeenAfterSnapshot;
        bool snapshotted;
        public SessionList List(string? cursor = null) => new(Live, 0);
        public Session? Get(string id) => Live.FirstOrDefault(s => s.Id == id)
            ?? (snapshotted && SeenAfterSnapshot?.Id == id ? SeenAfterSnapshot : null);
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class Suspending(string? session) : IHeadlessLauncher
    {
        public bool Composed => true;
        public Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct) => throw new NotSupportedException();
        public IReadOnlyList<HeadlessSuspended> Suspended() => session is null ? [] : [new(Guid.NewGuid(), session, "", null, false, 0)];
        public IReadOnlySet<string>? SuspendedSessions() => session is null ? null : new HashSet<string> { session };
    }

    // Resumes the session (its suspended marker already cleared, as Register clears it), then fails a second one: that call means the
    // first resume has been fully handled.
    sealed class Resuming(string session) : IHeadlessLauncher
    {
        public Func<RetentionResult?>? During;
        public RetentionResult? SeenDuring;
        public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Composed => true;
        public Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct) => throw new NotSupportedException();
        public IReadOnlyList<HeadlessSuspended> Suspended() =>
            [new(Guid.NewGuid(), session, "", null, false, 0), new(Guid.NewGuid(), Guid.NewGuid().ToString("D"), "", null, false, 0)];
        public IReadOnlySet<string>? SuspendedSessions() => new HashSet<string>();
        public Task<string?> ResumeAsync(HeadlessStart start, string resumed, CancellationToken ct)
        {
            if (resumed != session) { Done.TrySetResult(); return Task.FromResult<string?>("not this one"); }
            SeenDuring = During?.Invoke();
            return Task.FromResult<string?>(null);
        }
    }

    sealed class Locator : IAgentLocator { public string? Find(Launcher launcher, AgentConfig config) => null; }

    sealed class Accepting : ILaunchAccount
    {
        public Task<LaunchAccount> CheckAsync(string? expectedLogin, CancellationToken ct) => Task.FromResult(LaunchAccount.Allowed("t"));
    }

    (LaunchService Service, string Newest, string Old, string Waiting) Wired(Source source, int keep, bool archive = true, bool suspendOld = false,
        bool unreadable = false, Func<string, IHeadlessLauncher>? headless = null)
    {
        var old = T0.UtcDateTime.AddDays(-30);
        string newest = Guid.NewGuid().ToString("D"), plain = Guid.NewGuid().ToString("D"), waiting = Guid.NewGuid().ToString("D");
        Session(newest, T0.UtcDateTime.AddDays(-20));
        Session(plain, old);
        Session(waiting, old.AddDays(-1));
        source.Live = [new Session { Id = waiting, Agent = AgentKind.Copilot, Status = SessionStatus.Waiting, StatusSince = T0, UpdatedAt = T0, Activity = new Activity() }];
        var service = new LaunchService(new DeliveryGate(), source, null!, null!, null!, new Locator(), null!, new LaunchServiceOptions
        {
            CopilotHome = home, ClaudeHome = home, CodexHome = home, Time = time,
            Config = keep == 0 ? LaunchConfig.Default : LaunchConfig.Default with { ResumableKeep = keep, ResumableArchive = archive },
            Headless = headless?.Invoke(plain) ?? (unreadable ? new Suspending(null) : suspendOld ? new Suspending(plain) : null),
        }, log.Add, account: new Accepting());
        return (service, newest, plain, waiting);
    }

    bool Archived(string id) => Directory.Exists(Path.Combine(home, "session-state-archive", id));

    [Fact]
    public void Off_by_default_the_host_archives_nothing()
    {
        var (service, newest, old, waiting) = Wired(new Source(), keep: 0);

        Assert.Null(service.RetainResumable());
        Assert.False(Archived(newest) || Archived(old) || Archived(waiting));
    }

    [Fact]
    public void Turned_on_the_host_archives_an_old_session_past_the_cap_but_never_a_live_one()
    {
        var (service, newest, old, waiting) = Wired(new Source(), keep: 1);

        Assert.Equal(new RetentionResult(3, 1, 2, 0), service.RetainResumable());
        Assert.True(Archived(old));
        Assert.False(Archived(newest) || Archived(waiting));
    }

    [Fact]
    public void Turned_on_without_resumableArchive_the_host_counts_but_moves_nothing()
    {
        var (service, newest, old, waiting) = Wired(new Source(), keep: 1, archive: false);

        Assert.Equal(new RetentionResult(3, 1, 2, 0), service.RetainResumable());
        Assert.False(Archived(newest) || Archived(old) || Archived(waiting));
    }

    [Fact]
    public void A_suspended_headless_session_past_the_cap_is_kept()
    {
        var (service, newest, old, waiting) = Wired(new Source(), keep: 1, suspendOld: true);

        Assert.Equal(new RetentionResult(3, 0, 3, 0), service.RetainResumable());
        Assert.False(Archived(newest) || Archived(old) || Archived(waiting));
    }

    [Fact]
    public void While_discovery_is_held_nothing_is_decided_from_absence()
    {
        var (service, newest, old, waiting) = Wired(new Source { Held = new("a slow pass", [AgentKind.Copilot]) }, keep: 1);

        Assert.Null(service.RetainResumable());
        Assert.False(Archived(newest) || Archived(old) || Archived(waiting));
    }

    [Fact]
    public void When_suspended_sessions_cannot_be_read_nothing_is_decided()
    {
        var (service, newest, old, waiting) = Wired(new Source(), keep: 1, unreadable: true);

        Assert.Null(service.RetainResumable());
        Assert.False(Archived(newest) || Archived(old) || Archived(waiting));
    }

    [Fact]
    public void A_session_being_resumed_here_is_kept_and_released_after()
    {
        var (service, _, old, _) = Wired(new Source(), keep: 1);

        using (service.ResumingHold(old.ToUpperInvariant()))
        {
            Assert.Equal(new RetentionResult(3, 0, 3, 0), service.RetainResumable());
            Assert.False(Archived(old));
        }
        Assert.Equal(new RetentionResult(3, 1, 2, 0), service.RetainResumable());
        Assert.True(Archived(old));
    }

    [Fact]
    public void Discovery_held_after_the_pass_began_keeps_every_folder()
    {
        var source = new Source();
        var (service, newest, old, waiting) = Wired(source, keep: 1);
        source.HeldOnSnapshot = new("a slow pass", [AgentKind.Copilot]);

        Assert.Equal(new RetentionResult(3, 0, 3, 0), service.RetainResumable());
        Assert.False(Archived(newest) || Archived(old) || Archived(waiting));
    }

    [Fact]
    public void A_session_discovery_finds_after_the_pass_began_is_kept()
    {
        var source = new Source();
        var (service, _, old, _) = Wired(source, keep: 1);
        source.SeenAfterSnapshot = new Session { Id = old, Agent = AgentKind.Copilot, Status = SessionStatus.Working, StatusSince = T0, UpdatedAt = T0, Activity = new Activity() };

        Assert.Equal(new RetentionResult(3, 0, 3, 0), service.RetainResumable());
        Assert.False(Archived(old));
    }

    [Fact]
    public async Task A_resumed_suspended_session_is_kept_while_resuming_and_until_discovery_can_see_it()
    {
        Resuming? resuming = null;
        var (service, _, old, _) = Wired(new Source(), keep: 1, headless: plain => resuming = new Resuming(plain));
        resuming!.During = service.RetainResumable;

        service.ResumeSuspended(CancellationToken.None);
        await resuming.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(new RetentionResult(3, 0, 3, 0), resuming.SeenDuring);
        Assert.Equal(new RetentionResult(3, 0, 3, 0), service.RetainResumable());
        Assert.False(Archived(old));
        time.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(new RetentionResult(3, 1, 2, 0), service.RetainResumable());
        Assert.True(Archived(old));
    }
}
