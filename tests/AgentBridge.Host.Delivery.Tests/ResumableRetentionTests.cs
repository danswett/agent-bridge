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

        public bool CanArchive(ResumableFolder seen) => !Refuse.Contains(seen.Id);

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
    public void On_disk_restore_recreates_a_missing_session_state_folder()
    {
        var id = Guid.NewGuid().ToString("D");
        var archived = Path.Combine(home, "session-state-archive", id);
        Directory.CreateDirectory(archived);
        File.WriteAllText(Path.Combine(archived, "events.jsonl"), "{}");

        Assert.True(new CopilotResumableFolders(home, _ => false).Restore(id));
        Assert.True(File.Exists(Path.Combine(home, "session-state", id, "events.jsonl")));
    }

    // #8170 read: the dry run reports what a real pass would do, so a folder the mover would refuse is not counted as moved.
    [Fact]
    public void On_disk_a_dry_run_counts_a_folder_whose_archive_already_exists_as_a_real_pass_does()
    {
        string movable = Guid.NewGuid().ToString("D"), taken = Guid.NewGuid().ToString("D");
        Session(movable, T0.UtcDateTime.AddDays(-30));
        Session(taken, T0.UtcDateTime.AddDays(-31));
        Directory.CreateDirectory(Path.Combine(home, "session-state-archive", taken));
        var folders = new CopilotResumableFolders(home, _ => false);
        var limits = new RetentionLimits(0, TimeSpan.FromDays(14));

        var dry = new ResumableRetention(folders, time, _ => { }).Prune(limits with { DryRun = true }, _ => false);

        Assert.True(Directory.Exists(Path.Combine(home, "session-state", movable)));
        Assert.Equal(new ResumableRetention(folders, time, _ => { }).Prune(limits, _ => false), dry);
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

    // Resumes the session (its suspended marker already cleared, as Register clears it) and holds it as its keeper does, then fails a
    // second one: that call means the first resume has been fully handled.
    sealed class Resuming(string session, string home) : IHeadlessLauncher
    {
        public Func<RetentionResult?>? During;
        public RetentionResult? SeenDuring;
        public IDisposable? Keeper;
        public readonly List<(string Session, string Reason)> GaveUp = [];
        public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Composed => true;
        public Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct) => throw new NotSupportedException();
        public IReadOnlyList<HeadlessSuspended> Suspended() =>
            [new(Guid.NewGuid(), session, Work(home), null, false, 0), new(Guid.NewGuid(), Guid.NewGuid().ToString("D"), Work(home), null, false, 0)];
        public IReadOnlySet<string>? SuspendedSessions() => new HashSet<string>();
        public async Task<string?> ResumeAsync(HeadlessStart start, string resumed, CancellationToken ct)
        {
            if (resumed != session) { Done.TrySetResult(); return "not this one"; }
            Keeper = await ResumableHold.ShareAsync(home, session, ct);
            SeenDuring = During?.Invoke();
            return null;
        }
        public void GiveUpResume(Guid key, string session, string reason) => GaveUp.Add((session, reason));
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
            CopilotHome = home, ClaudeHome = home, CodexHome = home, Time = time, IsSystemDirectory = _ => false,
            // Recovery admits a resume only into an approved workspace (#10367); temp is a system directory, so the fixture allows it.
            Config = (keep == 0 ? LaunchConfig.Default : LaunchConfig.Default with { ResumableKeep = keep, ResumableArchive = archive }) with { Workspaces = [new("work", Work(home), false)] },
            Headless = headless?.Invoke(plain) ?? (unreadable ? new Suspending(null) : suspendOld ? new Suspending(plain) : null),
        }, l => { log.Add(l); OnLog?.Invoke(l); }, account: new Accepting());
        return (service, newest, plain, waiting);
    }

    Action<string>? OnLog;

    static string Work(string home) => Directory.CreateDirectory(Path.Combine(home, "work")).FullName;

    bool Archived(string id) => Directory.Exists(Path.Combine(home, "session-state-archive", id));

    [Theory]
    [InlineData("off by default")]
    [InlineData("discovery held")]
    [InlineData("suspended sessions unreadable")]
    public void Nothing_is_decided(string why)
    {
        var (service, newest, old, waiting) = why switch
        {
            "off by default" => Wired(new Source(), keep: 0),
            "discovery held" => Wired(new Source { Held = new("a slow pass", [AgentKind.Copilot]) }, keep: 1),
            _ => Wired(new Source(), keep: 1, unreadable: true),
        };

        Assert.Null(service.RetainResumable());
        Assert.False(Archived(newest) || Archived(old) || Archived(waiting));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Turned_on_the_host_counts_an_old_session_past_the_cap_but_never_a_live_one_and_archives_only_with_resumableArchive(bool archive)
    {
        var (service, newest, old, waiting) = Wired(new Source(), keep: 1, archive: archive);

        Assert.Equal(new RetentionResult(3, 1, 2, 0), service.RetainResumable());
        Assert.Equal(archive, Archived(old));
        Assert.False(Archived(newest) || Archived(waiting));
    }

    [Theory]
    [InlineData("suspended headless")]
    [InlineData("discovery held after the pass began")]
    [InlineData("found by discovery after the pass began")]
    public void A_session_past_the_cap_is_kept(string why)
    {
        var source = new Source();
        var (service, newest, old, waiting) = Wired(source, keep: 1, suspendOld: why == "suspended headless");
        if (why.StartsWith("discovery")) { source.HeldOnSnapshot = new("a slow pass", [AgentKind.Copilot]); }
        if (why.StartsWith("found")) { source.SeenAfterSnapshot = new Session { Id = old, Agent = AgentKind.Copilot, Status = SessionStatus.Working, StatusSince = T0, UpdatedAt = T0, Activity = new Activity() }; }

        Assert.Equal(new RetentionResult(3, 0, 3, 0), service.RetainResumable());
        Assert.False(Archived(newest) || Archived(old) || Archived(waiting));
    }

    [Fact]
    public async Task A_session_being_resumed_here_is_kept_and_released_after()
    {
        var (service, _, old, _) = Wired(new Source(), keep: 1);

        using ((await service.ResumingHoldAsync(old.ToUpperInvariant())).Hold)
        {
            Assert.Equal(new RetentionResult(3, 0, 3, 0), service.RetainResumable());
            Assert.False(Archived(old));
        }
        Assert.Equal(new RetentionResult(3, 1, 2, 0), service.RetainResumable());
        Assert.True(Archived(old));
    }

    // #8616: the keeper holds its session for as long as it runs it, not a grace period, and retention moves it the moment it lets go.
    [Fact]
    public async Task A_resumed_suspended_session_is_kept_while_resuming_and_while_its_keeper_holds_it()
    {
        Resuming? resuming = null;
        var (service, _, old, _) = Wired(new Source(), keep: 1, headless: plain => resuming = new Resuming(plain, home));
        resuming!.During = service.RetainResumable;

        service.ResumeSuspended(CancellationToken.None);
        await resuming.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(new RetentionResult(3, 0, 3, 0), resuming.SeenDuring);
        Assert.Equal(new RetentionResult(3, 0, 3, 1), service.RetainResumable());
        Assert.False(Archived(old));
        resuming.Keeper!.Dispose();
        Assert.Equal(new RetentionResult(3, 1, 2, 0), service.RetainResumable());
        Assert.True(Archived(old));
    }

    // #8616: a resume or keeper in another host process, of this profile or another, holds the session by file.
    [Fact]
    public async Task A_session_another_process_holds_is_kept_until_its_hold_ends()
    {
        var (service, _, old, _) = Wired(new Source(), keep: 1);

        using (await ResumableHold.ShareAsync(home, old))
        {
            Assert.Equal(new RetentionResult(3, 0, 3, 1), service.RetainResumable());
            Assert.False(Archived(old));
        }
        Assert.Equal(new RetentionResult(3, 1, 2, 0), service.RetainResumable());
        // #8678 review: kept after the move, so a sharer that opened it as the move let go is still seen by the next move (flock on Unix).
        Assert.True(File.Exists(Path.Combine(home, "agent-bridge-holds", old + ".hold")));
    }

    // #8678 review: a resumer gives up at its deadline, never a whole retry step past it.
    [Fact]
    public async Task A_resumer_waiting_out_a_move_gives_up_at_its_deadline()
    {
        var id = Guid.NewGuid().ToString("D");
        using var moving = ResumableHold.Alone(home, id);
        var waiting = ResumableHold.ShareAsync(home, id, within: TimeSpan.FromMilliseconds(120), time: time);
        await Task.Delay(400);
        Assert.False(waiting.IsCompleted);
        foreach (var step in new[] { 50, 50, 19 })
        {
            time.Advance(TimeSpan.FromMilliseconds(step));
            await Task.Delay(100);
            Assert.False(waiting.IsCompleted);
        }
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Null(await waiting.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task A_hold_is_shared_by_resumers_and_a_resumer_waits_out_a_move()
    {
        var id = Guid.NewGuid().ToString("D");
        var (a, b) = (await ResumableHold.ShareAsync(home, id), await ResumableHold.ShareAsync(home, id));
        Assert.True(a is not null && b is not null && ResumableHold.Alone(home, id) is null);
        a!.Dispose();
        b!.Dispose();
        var moving = ResumableHold.Alone(home, id);
        var waiting = ResumableHold.ShareAsync(home, id);
        await Task.Delay(200);
        Assert.False(waiting.IsCompleted);
        moving!.Dispose();
        using var held = await waiting;
        Assert.NotNull(held);
        Assert.NotNull(await ResumableHold.ShareAsync(home, "not-a-session"));
    }

    // #8678 review (fail closed): a suspended headless session whose hold cannot be taken is given up with why, never resumed unheld.
    [Fact]
    public async Task A_suspended_resume_whose_hold_cannot_be_taken_is_given_up_not_resumed()
    {
        Resuming? resuming = null;
        var (service, _, old, _) = Wired(new Source(), keep: 1, headless: plain => resuming = new Resuming(plain, home));
        service.ResumeHoldWait = TimeSpan.FromMilliseconds(100);

        using (ResumableHold.Alone(home, old))
        {
            service.ResumeSuspended(CancellationToken.None);
            await resuming!.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Null(resuming.Keeper);
        Assert.Contains((old, LaunchService.HoldRefused(old)), resuming.GaveUp);
    }

    // #8616: each move forgets the cached resume list before the next is decided, so no launch meanwhile is offered the moved session.
    [Fact]
    public void Each_move_forgets_the_cached_resume_list_at_once()
    {
        var (service, _, old, _) = Wired(new Source(), keep: 1);
        var dir = Path.Combine(home, "session-state", old);
        File.WriteAllText(Path.Combine(dir, "workspace.yaml"), "summary: Old work\n");
        File.SetLastWriteTimeUtc(Path.Combine(dir, "workspace.yaml"), T0.UtcDateTime.AddDays(-30));
        Directory.SetLastWriteTimeUtc(dir, T0.UtcDateTime.AddDays(-30));
        Assert.Contains(service.Resumable.Read(["copilot"]), e => e.Id == old);
        bool? listed = null;
        OnLog = l => { if (l.Contains($"archived {old}", StringComparison.Ordinal)) { listed = service.Resumable.Read(["copilot"]).Any(e => e.Id == old); } };

        Assert.Equal(1, service.RetainResumable()!.Archived);
        Assert.False(listed);
    }
}
