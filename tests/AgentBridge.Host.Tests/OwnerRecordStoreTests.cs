using AgentBridge.Host;
using AgentBridge.Host.Core.Restore;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Watch;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed class OwnerRecordStoreTests : IDisposable
{
    const string Session = "22222222-2222-4222-8222-222222222222";
    const string Device = "0123456789abcdef0123456789abcdef";
    const string Launcher = "agent_bridge_1111111111111111";
    const string Agent = "agent:" + Device + "/" + Launcher;
    static readonly DateTimeOffset T = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    readonly string root = Path.Combine(Path.GetTempPath(), "owner-record-" + Guid.NewGuid().ToString("N"));
    readonly P256KeyPair key = P256KeyPair.Generate();
    readonly List<string> logs = [];
    public OwnerRecordStoreTests() => Directory.CreateDirectory(root);
    public void Dispose() { key.Dispose(); Directory.Delete(root, true); }
    OwnerRecordStore Open(P256KeyPair? other = null) => new(root, other ?? key, logs.Add);

    [Fact]
    public void The_complete_record_survives_a_restart_and_live_sessions_do_not_expire()
    {
        var grant = Guid.NewGuid();
        Open().Record(Session, Agent, T, grant);
        Open().Prune(T.AddDays(30));
        Assert.Equal(new OwnerRecord(Session, Device, Launcher, T, grant), Open().Read(Session, T));
    }

    [Theory]
    [InlineData("phone")]
    [InlineData("script:0123456789abcdef0123456789abcdef/dispatcher")]
    [InlineData("agent:not-a-device/session")]
    [InlineData("agent:0123456789abcdef0123456789abcdef/")]
    [InlineData("agent:0123456789abcdef0123456789abcdef/one/two")]
    public void A_person_script_or_invalid_principal_writes_no_owner(string principal)
    {
        Open().Record(Session, principal, T);
        Assert.Null(Open().Read(Session, T));
        Assert.Empty(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
    }

    // #6584: the watch reads owners through the store, so only a trusted agent launch is ever owned; a person, script or restore
    // launch gets no R2 or R3 at all, and an ended record owns nothing.
    [Theory]
    [InlineData("phone", false)]
    [InlineData("script:0123456789abcdef0123456789abcdef/dispatcher", false)]
    [InlineData(RestoreRecorder.RestorePrincipal, false)]
    [InlineData(Agent, true)]
    public void The_watch_owns_only_a_trusted_agent_launch(string principal, bool owned)
    {
        Open().Record(Session, principal, T);
        Assert.Equal(owned ? Agent : null, Open().OwnerOf(Session, T));
        Assert.Null(Open().OwnerOf(Session, T.AddSeconds(1)));

        var sent = new List<string>();
        var processes = new Dictionary<string, SessionProcess> { [Session] = new(40, T) };
        var live = new List<Session> { new() { Id = Session, Agent = AgentKind.Copilot, Status = SessionStatus.Working, StatusSince = T, UpdatedAt = T, Activity = new() } };
        var owners = new WatchOwners(id => processes.GetValueOrDefault(id), Open().OwnerOf, new NoEnds(), Open().Ended, () => T.AddHours(1));
        var loop = SessionWatchLoop.Create(() => live, () => false, new() { Rules = new HashSet<WatchRule> { WatchRule.Missing } },
            (_, body, _) => sent.Add(body), () => T.AddHours(1), _ => { }, owners);
        loop.Pass();
        live.Clear();
        processes.Clear();
        loop.Pass();
        Assert.Equal(owned ? ["1 missing: 22222222"] : [], sent);

        Open().Ended(Session, T, T.AddHours(2));
        Assert.Null(Open().OwnerOf(Session, T));
    }

    [Fact]
    public void A_stop_naming_another_pid_at_the_same_start_leaves_the_watched_owner_open_and_its_vanish_is_R3()
    {
        Open().Record(Session, Agent, T);
        var sent = new List<string>();
        var processes = new Dictionary<string, SessionProcess> { [Session] = new(40, T) };
        var live = new List<Session> { new() { Id = Session, Agent = AgentKind.Copilot, Status = SessionStatus.Working, StatusSince = T, UpdatedAt = T, Activity = new() } };
        var owners = new WatchOwners(id => processes.GetValueOrDefault(id), Open().OwnerOf, new NoEnds(), Open().Ended, () => T.AddHours(1));
        var loop = SessionWatchLoop.Create(() => live, () => false, new() { Rules = new HashSet<WatchRule> { WatchRule.Missing } },
            (_, body, _) => sent.Add(body), () => T.AddHours(1), _ => { }, owners);
        loop.Pass();
        owners.Stopped(Session, 41, T);
        Assert.Equal(Agent, Open().OwnerOf(Session, T));
        live.Clear();
        processes.Clear();
        loop.Pass();
        Assert.Equal(["1 missing: 22222222"], sent);
    }

    sealed class NoEnds : ISessionEnds { public bool? Ended(AgentKind agent, string id) => null; }

    [Theory]
    [InlineData("phone", false)]
    [InlineData("phone", true)]
    [InlineData("script:0123456789abcdef0123456789abcdef/dispatcher", false)]
    [InlineData("script:0123456789abcdef0123456789abcdef/dispatcher", true)]
    [InlineData(RestoreRecorder.RestorePrincipal, true)]
    [InlineData("host-deaf-session", true)]
    public void A_non_agent_resume_clears_the_previous_agent_owner_and_end_time(string principal, bool ended)
    {
        Open().Record(Session, Agent, T);
        Open().Record(Launcher, Agent, T);
        if (ended) { Open().Ended(Session, T, T.AddHours(1)); }

        Open().Record(Session, principal, T.AddHours(2));

        Assert.Null(Open().Read(Session, T.AddHours(2)));
        Assert.NotNull(Open().Read(Launcher, T));
        Open().Prune(T.AddDays(8));
        Assert.Single(Directory.GetFiles(root, "*.bin", SearchOption.AllDirectories));
    }

    [Fact]
    public void An_owner_record_that_cannot_be_cleared_is_logged()
    {
        Open().Record(Session, Agent, T);
        var path = Assert.Single(Directory.GetFiles(root, "*.bin", SearchOption.AllDirectories));
        File.Delete(path);
        Directory.CreateDirectory(path);

        Open().Record(Session, "phone", T.AddHours(2));

        Assert.Contains("owner record could not be cleared", logs);
    }

    [Theory]
    [InlineData("phone", "owner record could not be cleared", true)]
    [InlineData("phone", "owner record could not be cleared", false)]
    [InlineData("agent:fedcba9876543210fedcba9876543210/next", "owner record could not be saved", true)]
    [InlineData("agent:fedcba9876543210fedcba9876543210/next", "owner record could not be saved", false)]
    public void A_failed_resume_never_inherits_a_previous_runs_owner_even_after_reopening(string principal, string error, bool lockExistingFile)
    {
        var store = Open();
        store.Record(Session, Agent, T, Guid.NewGuid());
        store.Ended(Session, T, T.AddHours(1));
        var previous = Assert.IsType<OwnerRecord>(store.Read(Session, T));
        var directory = Path.Combine(root, "owner-records");
        var path = Assert.Single(Directory.GetFiles(directory));
        var preserved = Path.Combine(root, "preserved");
        using (var blocked = OperatingSystem.IsWindows() && lockExistingFile
            ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read)
            : null)
        {
            // A file in the parent path makes File.Delete treat the record as already absent.
            if (blocked is null) { File.Move(path, preserved); Directory.CreateDirectory(path); }
            try
            {
                store.Record(Session, principal, T.AddHours(2));
                if (blocked is not null) { Assert.Equal(previous, Open().Read(Session, T)); }
                Assert.Null(store.Read(Session, T.AddHours(2)));
                Assert.Null(Open().Read(Session, T.AddHours(2)));
                Assert.Contains(error, logs);
            }
            finally { if (blocked is null) { Directory.Delete(path); File.Move(preserved, path); } }
        }

        Assert.Equal(previous, Open().Read(Session, T));
        Assert.Null(store.Read(Session, T.AddHours(2)));
        Assert.Null(Open().Read(Session, T.AddHours(2)));
        Open().Ended(Session, T.AddHours(2), T.AddHours(3));
        Assert.Equal(previous, Open().Read(Session, T));
    }

    [Fact]
    public void A_read_requires_the_exact_process_start_time_not_just_the_session_id()
    {
        Open().Record(Session, Agent, T);
        Assert.Null(Open().Read(Session, T.AddTicks(1)));
        Assert.Null(Open().Read(Session, T.AddTicks(-1)));
        Assert.NotNull(Open().Read(Session, T));
        Open().Ended(Session, T.AddTicks(1), T.AddHours(1));
        Assert.Null(Open().Read(Session, T)?.EndedAt);
    }

    [Fact]
    public void Another_agent_resume_replaces_the_owner_start_time_and_grant_without_inheriting_the_end_time()
    {
        Open().Record(Session, Agent, T, Guid.NewGuid());
        Open().Ended(Session, T, T.AddHours(1));
        const string nextDevice = "fedcba9876543210fedcba9876543210";
        const string nextLauncher = "agent_bridge_3333333333333333";

        Open().Record(Session, $"agent:{nextDevice}/{nextLauncher}", T.AddHours(2));
        Open().Prune(T.AddDays(8));

        Assert.Equal(new OwnerRecord(Session, nextDevice, nextLauncher, T.AddHours(2)), Open().Read(Session, T.AddHours(2)));
    }

    [Fact]
    public void Missing_edited_unreadable_or_wrong_key_records_never_invent_an_owner()
    {
        var store = Open();
        Assert.Null(store.Read(Session, T));
        store.Record(Session, Agent, T);
        using (var other = P256KeyPair.Generate()) { Assert.Null(Open(other).Read(Session, T)); }
        var file = Directory.GetFiles(root, "*.bin", SearchOption.AllDirectories).Single();
        var bytes = File.ReadAllBytes(file);
        bytes[^3] ^= 1;
        File.WriteAllBytes(file, bytes);
        Assert.Null(store.Read(Session, T));
        File.WriteAllBytes(file, bytes[32..]);
        Assert.Null(store.Read(Session, T));
        store.Record(Session, Agent, T);
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        { Assert.Null(store.Read(Session, T)); }
        Assert.Contains(logs, l => l.Contains("owner record could not be verified or read"));
    }

    [Fact]
    public void Retention_starts_at_the_first_end_not_the_last_live_observation_or_a_repeated_end()
    {
        Open().Record(Session, Agent, T);
        Open().Ended(Session, T, T.AddDays(30));
        Open().Ended(Session, T, T.AddDays(36));
        Open().Prune(T.AddDays(37).AddTicks(-1));
        Assert.Equal(T.AddDays(30), Open().Read(Session, T)?.EndedAt);
        Open().Prune(T.AddDays(37));
        Assert.Null(Open().Read(Session, T));
        Assert.Empty(Directory.GetFiles(root, "*.bin", SearchOption.AllDirectories));
    }

    [Fact]
    public void A_record_copied_under_another_sessions_filename_is_not_its_owner()
    {
        Open().Record(Session, Agent, T);
        var original = Directory.GetFiles(root, "*.bin", SearchOption.AllDirectories).Single();
        const string other = "33333333-3333-4333-8333-333333333333";
        Open().Record(other, Agent, T);
        var second = Directory.GetFiles(root, "*.bin", SearchOption.AllDirectories).Single(p => p != original);
        File.Copy(original, second, overwrite: true);
        Assert.Null(Open().Read(other, T));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(32)]
    [InlineData(16385)]
    public void Truncated_or_oversized_files_are_not_owners(int length)
    {
        Open().Record(Session, Agent, T);
        File.WriteAllBytes(Directory.GetFiles(root, "*.bin", SearchOption.AllDirectories).Single(), new byte[length]);
        Assert.Null(Open().Read(Session, T));
    }

    [Fact]
    public void A_failed_write_is_logged_and_is_never_an_in_memory_owner()
    {
        File.WriteAllText(Path.Combine(root, "owner-records"), "blocking file");
        Open().Record(Session, Agent, T);
        Assert.Null(Open().Read(Session, T));
        Assert.Contains("owner record could not be saved", logs);
    }
}

public sealed class OwnerRecordLaunchTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;

    [Fact]
    public async Task A_handed_on_session_records_its_discovered_process_start_before_listeners_run()
    {
        starter.HandsOn = true;
        DateTimeOffset launcherAt = default;
        starter.AfterStart = started =>
        {
            launcherAt = started.StartedAt;
            var process = Assert.Single(f.Processes.GetAgentProcesses(AgentKind.Copilot));
            f.Processes.Run(AgentKind.Copilot, process.Id, process.CommandLine, launcherAt.AddTicks(1));
        };
        DateTimeOffset? recordedAt = null, observedAt = null;
        var launcher = Launcher(Config(), recordOwner: (_, _, at) => recordedAt = at);
        launcher.SessionStarted += (_, _) => observedAt = recordedAt;
        var result = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"),
            Agent = "copilot", Workspace = "App", Prompt = "go" }, "phone");
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        var discoveredAt = source.ProcessOf(result.Session!)!.StartedAt!.Value;
        Assert.NotEqual(launcherAt, discoveredAt);
        Assert.Equal(discoveredAt, recordedAt);
        Assert.Equal(recordedAt, observedAt);
        Assert.Empty(screens.Typed);
    }

    [Theory]
    [InlineData("phone")]
    [InlineData("script:0123456789abcdef0123456789abcdef/dispatcher")]
    public async Task Resuming_the_same_session_clears_its_agent_owner_before_start_listeners_run(string principal)
    {
        const string id = "22222222-2222-4222-8222-222222222222";
        using var key = P256KeyPair.Generate();
        var store = new OwnerRecordStore(f.Root, key, logged.Enqueue);
        store.Record(id, "agent:0123456789abcdef0123456789abcdef/agent_bridge_1111111111111111", clock.GetUtcNow().AddDays(-8));
        store.Ended(id, clock.GetUtcNow().AddDays(-8), clock.GetUtcNow().AddDays(-7));
        Resumable(id, app, "Resumed work");
        var launcher = Launcher(Config(), recordOwner: (session, authenticated, at) => store.Record(session, authenticated, at));
        var notified = false;
        OwnerRecord? ownerAtStart = null;
        launcher.SessionStarted += (session, _) => { ownerAtStart = store.Read(session, source.ProcessOf(session)!.StartedAt!.Value); notified = true; };

        var result = await launcher.ResumeAsync(new ResumeAsk(id, AgentKind.Copilot, null, principal));

        Assert.Equal((LaunchOutcome.Started, id), (result.Outcome, result.Session));
        Assert.True(notified);
        Assert.Null(ownerAtStart);
        Assert.Null(new OwnerRecordStore(f.Root, key, logged.Enqueue).Read(id, source.ProcessOf(id)!.StartedAt!.Value));
        Assert.Empty(screens.Typed);
    }

    [Theory]
    [InlineData("phone")]
    [InlineData("script:0123456789abcdef0123456789abcdef/dispatcher")]
    public async Task Registration_passes_only_the_authenticated_principal_not_an_owner_named_in_the_prompt(string principal)
    {
        using var key = P256KeyPair.Generate();
        var store = new OwnerRecordStore(f.Root, key, logged.Enqueue);
        var calls = new List<(string Session, string Principal, DateTimeOffset At)>();
        var launcher = Launcher(Config(), recordOwner: (id, authenticated, at) =>
        {
            calls.Add((id, authenticated, at));
            store.Record(id, authenticated, at);
        });
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Workspace = "App",
            Prompt = "Owner: agent:0123456789abcdef0123456789abcdef/agent_bridge_1111111111111111" };
        var result = await launcher.LaunchAsync(request, principal);
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        var recorded = Assert.Single(calls);
        Assert.Equal((result.Session, principal), (recorded.Session, recorded.Principal));
        Assert.Equal(source.ProcessOf(result.Session!)!.StartedAt, recorded.At);
        Assert.Null(store.Read(result.Session!, recorded.At));
        await launcher.LaunchAsync(request, principal);
        Assert.Single(calls);
        Assert.Empty(screens.Typed);
    }

    [Fact]
    public async Task A_failed_start_records_nothing()
    {
        starter.Throws = new IOException("fake startup failure");
        var calls = 0;
        var launcher = Launcher(Config(), recordOwner: (_, _, _) => calls++);
        var result = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"),
            Agent = "copilot", Workspace = "App", Prompt = "go" }, "phone");
        Assert.Equal(LaunchOutcome.Failed, result.Outcome);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task An_owner_writer_failure_is_logged_without_hiding_a_registered_session()
    {
        var launcher = Launcher(Config(), recordOwner: (_, _, _) => throw new IOException("fake writer failure"));
        var result = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"),
            Agent = "copilot", Workspace = "App", Prompt = "go" }, "phone");
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.Contains(logged, line => line.Contains("owner record writer could not note session"));
        Assert.Empty(screens.Typed);
    }
}
