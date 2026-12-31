using System.Text.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed class LiteLaunchLogTests : IDisposable
{
    const string Id = "11111111-1111-1111-1111-111111111111";
    readonly string root = Path.Combine(Path.GetTempPath(), "lite-launch-" + Guid.NewGuid().ToString("N"));
    readonly P256KeyPair key = P256KeyPair.Generate();
    readonly List<string> log = [];
    SessionProcess? process = new(42, DateTimeOffset.UnixEpoch.AddTicks(1234567));
    string active = Id;
    bool ended;
    public LiteLaunchLogTests() => Directory.CreateDirectory(root);
    public void Dispose() { key.Dispose(); Directory.Delete(root, true); }
    LiteLaunchLog Open() => new(id => id == active ? process : null, root, key, log.Add, _ => ended);
    static void Launch(LiteLaunchLog launches, string mode = LaunchProtocol.Ask) =>
        launches.Launched(Id, new LaunchedWith { Agent = "copilot", Permissions = mode });
    static Task<GateDecision> All(LiteLaunchLog launches, AgentMessagingSettings settings) =>
        new AllowlistedAllTargetsGate(launches, () => settings).CheckAsync(null!, Id);
    static AgentMessagingSettings Enabled => new()
    {
        Remote = AgentMessagingSettings.OwnAccount, RemoteSet = true,
        AllowAllLaunchedTargets = true
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_ask_launch_record_is_not_proof_of_forced_ask_isolation_even_after_restart(bool restart)
    {
        var launches = Open(); Launch(launches);
        if (restart) { launches = Open(); }
        Assert.Equal(LaunchProtocol.Ask, launches.PermissionsOf(Id));
        var refused = await new ForcedAskGate(launches).CheckAsync(null!, Id);
        Assert.Equal(GateDecision.Refuse("forcedAskUnproven"), refused);
        Assert.Single(Directory.GetFiles(root));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_in_process_resume_keeps_ask_mode_and_receipt_without_inventing_isolation_proof(bool restart)
    {
        var launches = Open(); Launch(launches);
        active = "22222222-2222-2222-2222-222222222222";
        if (restart) { launches = Open(); }
        Assert.Equal(LaunchProtocol.Ask, launches.PermissionsOf(active));
        Assert.Equal(GateDecision.Refuse("forcedAskUnproven"), await new ForcedAskGate(launches).CheckAsync(null!, active));
        Assert.True(LiteComposition.TargetFence(launches, () => Enabled, () => true)(active)());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_ask_launch_receives_under_the_same_grants_and_fences_as_allow_all_even_after_restart(bool restart)
    {
        var launches = Open(); Launch(launches);
        if (restart) { launches = Open(); }
        bool Fence(AgentMessagingSettings s, bool on = true) => LiteComposition.TargetFence(launches, () => s, () => on)(Id)();
        Assert.True(Fence(Enabled));
        Assert.False(Fence(Enabled, on: false));
        Assert.False(Fence(Enabled with { Remote = AgentMessagingSettings.Off }));
        Assert.False(Fence(Enabled with { AllowAllLaunchedTargets = false }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unknown_discovery_or_start_time_keeps_evidence_but_never_authorises_capture(bool unknownStart)
    {
        Launch(Open()); var original = process;
        var path = Path.Combine(root, LiteLaunchLog.FileName); var evidence = File.ReadAllBytes(path);
        process = unknownStart ? process! with { StartedAt = null } : null;
        var launches = Open(); launches.Prune();
        Assert.Null(launches.Capture(Id));
        Assert.Null(launches.PermissionsOf(Id));
        Assert.Equal(evidence, File.ReadAllBytes(path));
        process = original;
        Assert.Equal(LaunchProtocol.Ask, launches.PermissionsOf(Id));
        Assert.Equal(LaunchProtocol.Ask, Open().PermissionsOf(Id));
    }

    [Fact]
    public void Native_exit_probe_distinguishes_live_exact_process_from_exit_and_reuse()
    {
        using var current = System.Diagnostics.Process.GetCurrentProcess();
        var bound = new SessionProcess(current.Id, new DateTimeOffset(current.StartTime.ToUniversalTime()));
        Assert.False(LiteComposition.ProcessEnded(bound));
        // #8939: only a verified exit or an absent pid has ended. A start mismatch alone, inside the slack or outside it, keeps the
        // record (the design note): Capture refuses the mismatch, so it is held, never pruned.
        Assert.False(LiteComposition.ProcessEnded(bound with { StartedAt = bound.StartedAt!.Value.AddMilliseconds(400) }));
        Assert.False(LiteComposition.ProcessEnded(bound with { StartedAt = bound.StartedAt!.Value.AddMilliseconds(-400) }));
        Assert.False(LiteComposition.ProcessEnded(bound with { StartedAt = bound.StartedAt!.Value.AddMilliseconds(1500) }));
        Assert.True(LiteComposition.ProcessEnded(bound with { Id = int.MaxValue }));
        // #8628: a seat restore or watch holds a reused pid (start outside the slack) as unproved, never as its holder running.
        Assert.False(LiteComposition.ProcessGone(bound with { StartedAt = bound.StartedAt!.Value.AddMilliseconds(400) }));
        Assert.Null(LiteComposition.ProcessGone(bound with { StartedAt = bound.StartedAt!.Value.AddMilliseconds(1500) }));
    }

    // #8939: on Linux a restarted host re-estimates a live process's start up to about a second off. The persisted grant
    // still names that process, so it stays a reply target, and a relaunch record for it never makes the capture ambiguous.
    [Theory]
    [InlineData(400)]
    [InlineData(-400)]
    public void A_host_restart_that_re_estimates_the_same_process_start_within_a_second_keeps_its_launch_grant(int offsetMs)
    {
        Launch(Open(), LaunchProtocol.AllowAll);
        process = process! with { StartedAt = process.StartedAt!.Value.AddMilliseconds(offsetMs) };
        var launches = Open();
        Assert.Equal(LaunchProtocol.AllowAll, launches.PermissionsOf(Id));
        Assert.True(LiteComposition.TargetFence(launches, () => Enabled, () => true)(Id)());
        Launch(launches, LaunchProtocol.AllowAll);
        Assert.Equal(LaunchProtocol.AllowAll, Open().PermissionsOf(Id));
        Assert.Equal(Id, Open().LaunchSessionOf(Id));
    }

    [Theory]
    [InlineData(1500)]
    [InlineData(-1500)]
    public void A_reused_pid_whose_start_is_outside_the_slack_never_inherits_the_launch_grant(int offsetMs)
    {
        Launch(Open(), LaunchProtocol.AllowAll);
        process = process! with { StartedAt = process.StartedAt!.Value.AddMilliseconds(offsetMs) };
        var launches = Open();
        Assert.Null(launches.PermissionsOf(Id));
        Assert.False(LiteComposition.TargetFence(launches, () => Enabled, () => true)(Id)());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_verified_exited_or_reused_process_is_refused_and_pruned_across_restarts(bool reuse)
    {
        var launches = Open(); Launch(launches);
        var original = process;
        process = reuse ? process! with { StartedAt = process.StartedAt!.Value.AddMilliseconds(1500) } : process! with { Id = 43 };
        ended = true;
        Assert.Null(launches.PermissionsOf(Id));
        Assert.Null(Open().PermissionsOf(Id));
        process = original; ended = false;
        Assert.Null(Open().PermissionsOf(Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reopening_the_original_id_cannot_erase_or_inherit_the_resumed_process_launch(bool restart)
    {
        const string resumed = "22222222-2222-2222-2222-222222222222";
        var bound = process!;
        var live = new Dictionary<string, SessionProcess> { [Id] = bound };
        LiteLaunchLog Reopen() => new(id => live.GetValueOrDefault(id), root, key, log.Add, p => p == bound && ended);
        var launches = Reopen(); Launch(launches, LaunchProtocol.AllowAll);
        var settings = Enabled with { AllowAllLaunchedTargets = false, AllowAllTargets = true, AllowAllTargetSessions = [Id] };
        var oldFence = LiteComposition.TargetFence(launches, () => settings, () => true)(Id);
        live.Remove(Id); live[resumed] = bound;
        var resumedFence = LiteComposition.TargetFence(launches, () => settings, () => true)(resumed);
        var evidence = File.ReadAllBytes(Path.Combine(root, LiteLaunchLog.FileName));
        live[Id] = new(43, bound.StartedAt!.Value.AddMinutes(1));
        launches.Prune();
        if (restart) { launches = Reopen(); }
        Assert.Equal(evidence, File.ReadAllBytes(Path.Combine(root, LiteLaunchLog.FileName)));
        Assert.True((await new AllowlistedAllTargetsGate(launches, () => settings).CheckAsync(null!, resumed)).Allowed);
        Assert.Equal(Id, launches.LaunchSessionOf(resumed));
        Assert.True(resumedFence());
        Assert.False(oldFence());
        Assert.Null(launches.Capture(Id));
        Assert.False((await All(launches, settings)).Allowed);
        Assert.False((await All(launches, Enabled)).Allowed);
        ended = true; launches.Prune();
        Assert.False(resumedFence());
        ended = false;
        Assert.Null(Reopen().Capture(resumed));
    }

    [Theory]
    [InlineData(false, LaunchProtocol.Ask)]
    [InlineData(true, LaunchProtocol.Ask)]
    [InlineData(false, LaunchProtocol.AllowAll)]
    [InlineData(true, LaunchProtocol.AllowAll)]
    public async Task Recording_a_replacement_launch_preserves_each_live_process_and_its_original_grant(bool restart, string mode)
    {
        const string resumed = "22222222-2222-2222-2222-222222222222";
        var bound = process!;
        var live = new Dictionary<string, SessionProcess> { [Id] = bound };
        LiteLaunchLog Reopen() => new(id => live.GetValueOrDefault(id), root, key, log.Add, p => p == bound && ended);
        var launches = Reopen(); Launch(launches, LaunchProtocol.AllowAll);
        var settings = Enabled with { AllowAllLaunchedTargets = false, AllowAllTargets = true, AllowAllTargetSessions = [Id] };
        var oldFence = LiteComposition.TargetFence(launches, () => settings, () => true)(Id);
        live.Remove(Id); live[resumed] = bound;
        launches = Reopen();
        var resumedFence = LiteComposition.TargetFence(launches, () => settings, () => true)(resumed);
        live[Id] = new(43, bound.StartedAt!.Value.AddMinutes(1));
        Assert.Null(launches.Capture(Id));
        Launch(launches, mode);
        if (restart) { launches = Reopen(); }
        Assert.Equal(LaunchProtocol.AllowAll, launches.PermissionsOf(resumed));
        Assert.Equal(Id, launches.LaunchSessionOf(resumed));
        Assert.True((await new AllowlistedAllTargetsGate(launches, () => settings).CheckAsync(null!, resumed)).Allowed);
        Assert.True(resumedFence());
        Assert.False(oldFence());
        Assert.Equal(mode, launches.PermissionsOf(Id));
        // An ask launch receives under the same grants as allow-all (#6159).
        Assert.True((await All(launches, settings)).Allowed);
        ended = true; launches.Prune();
        Assert.Null(Reopen().Capture(resumed));
        Assert.Equal(mode, Reopen().PermissionsOf(Id));
        Assert.Empty(log);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("unknown-start")]
    [InlineData("pid")]
    [InlineData("start")]
    [InlineData("ended")]
    [InlineData("ambiguous")]
    public void A_resumed_id_never_substitutes_for_exact_unambiguous_live_process_evidence(string change)
    {
        var current = Id;
        var launches = new LiteLaunchLog(id => id == current ? process : null, root, key, log.Add, _ => ended);
        Launch(launches, LaunchProtocol.AllowAll);
        current = "22222222-2222-2222-2222-222222222222";
        Assert.Equal(LaunchProtocol.AllowAll, launches.PermissionsOf(current));
        switch (change)
        {
            case "unknown": process = null; break;
            case "unknown-start": process = process! with { StartedAt = null }; break;
            case "pid": process = process! with { Id = 43 }; break;
            case "start": process = process! with { StartedAt = process.StartedAt!.Value.AddMilliseconds(1500) }; break;
            case "ended": ended = true; break;
            case "ambiguous": launches.Launched(current, new LaunchedWith { Agent = "copilot", Permissions = LaunchProtocol.AllowAll }); break;
        }
        Assert.Null(launches.PermissionsOf(current));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_hand_started_session_never_receives_even_if_listed_or_all_launched_is_enabled(bool listed)
    {
        var settings = Enabled with { AllowAllTargetSessions = listed ? [Id] : [] };
        Assert.False((await All(Open(), settings)).Allowed);
        Assert.False((await new ForcedAskGate(Open()).CheckAsync(null!, Id)).Allowed);
    }

    [Theory]
    [InlineData(LaunchProtocol.AllowAll)]
    [InlineData(LaunchProtocol.Ask)]
    public async Task The_all_launched_switch_survives_restart_requires_remote_and_leaves_the_exact_list_path_unchanged(string mode)
    {
        Launch(Open(), mode);
        var launches = Open();
        Assert.True((await All(launches, Enabled)).Allowed);
        Assert.False((await All(launches, Enabled with { Remote = AgentMessagingSettings.Off })).Allowed);
        Assert.False((await All(launches, Enabled with { AllowAllLaunchedTargets = false })).Allowed);
        var listed = Enabled with { AllowAllLaunchedTargets = false, AllowAllTargets = true, AllowAllTargetSessions = [Id] };
        Assert.True((await All(launches, listed)).Allowed);
        Assert.False((await All(launches, listed with { AllowAllTargets = false })).Allowed);
    }

    [Theory]
    [InlineData("""{"remote":"own-account"}""")]
    [InlineData("""{"scope":"same-person"}""")]
    public void The_switch_defaults_on_once_messaging_is_explicitly_on(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.True(AgentMessagingSettings.Read(doc.RootElement).Settings.AllowAllLaunchedTargets);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"allowAllLaunchedTargets":true}""")]
    [InlineData("""{"remote":"off","allowAllLaunchedTargets":true}""")]
    [InlineData("""{"scope":"off"}""")]
    [InlineData("""{"remote":"own-account","allowAllLaunchedTargets":false}""")]
    [InlineData("""{"scope":"same-person","allowAllLaunchedTargets":false}""")]
    [InlineData("""{"remote":"own-account","allowAllLaunchedTargets":"yes"}""")]
    [InlineData("""{"remote":"own-account","allowAllLaunchedTargets":null}""")]
    public void The_switch_stays_off_without_an_explicit_on_and_an_explicit_false_or_invalid_value_never_opens_it(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.False(AgentMessagingSettings.Read(doc.RootElement).Settings.AllowAllLaunchedTargets);
    }

    // #5884: a fresh install seeds scope same-person and nothing else, so a session this host launched receives with no hand-set grant.
    [Fact]
    public async Task A_launched_session_in_any_mode_receives_by_default_while_hand_started_or_killed_targets_do_not()
    {
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "agentMessaging.scope", "same-person"], root, TextWriter.Null, TextWriter.Null));
        var launches = Open(); Launch(launches, LaunchProtocol.AllowAll);
        var gate = new AllowlistedAllTargetsGate(launches, () => HostSettings.CurrentAgentMessaging(root));
        Assert.True((await gate.CheckAsync(null!, Id)).Allowed);
        Assert.True(LiteComposition.TargetFence(launches, () => HostSettings.CurrentAgentMessaging(root), () => true)(Id)());
        Assert.False((await gate.CheckAsync(null!, "22222222-2222-2222-2222-222222222222")).Allowed);

        var ask = Open(); Launch(ask);
        Assert.True(LiteComposition.TargetFence(ask, () => HostSettings.CurrentAgentMessaging(root), () => true)(Id)());

        Launch(launches, LaunchProtocol.AllowAll);
        Assert.True((await gate.CheckAsync(null!, Id)).Allowed);
        new LiteKill(root).Kill();
        Assert.False((await gate.CheckAsync(null!, Id)).Allowed);
    }

    [Fact]
    public void A_person_can_set_the_switch_with_the_existing_config_command()
    {
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "agentMessaging.remote", "own-account"], root, TextWriter.Null, TextWriter.Null));
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "agentMessaging.allowAllLaunchedTargets", "true"], root, TextWriter.Null, TextWriter.Null));
        Assert.True(HostSettings.CurrentAgentMessaging(root).AllowAllLaunchedTargets);
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "agentMessaging.allowAllLaunchedTargets", "false"], root, TextWriter.Null, TextWriter.Null));
        Assert.False(HostSettings.CurrentAgentMessaging(root).AllowAllLaunchedTargets);
        new LiteKill(root).Kill();
        Assert.False(new LiteKill(root).On);
        Assert.False(HostSettings.CurrentAgentMessaging(root).AllowAllLaunchedTargets);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_corrupt_or_tampered_launch_file_loads_empty(bool validJson)
    {
        Launch(Open());
        var path = Assert.Single(Directory.GetFiles(root));
        File.WriteAllText(path, validJson ? """{"11111111-1111-1111-1111-111111111111":{"Permissions":"allowAll","Process":{"Id":42,"StartedAt":"1970-01-01T00:00:00Z"}}}""" : "{broken");
        Assert.Null(Open().PermissionsOf(Id));
        Assert.NotEmpty(log);
    }

    [Fact]
    public void A_dead_session_is_pruned_and_an_unknown_start_time_never_counts()
    {
        Launch(Open()); var original = process; process = null; ended = true;
        Assert.Null(Open().PermissionsOf(Id));
        process = original; ended = false; Assert.Null(Open().PermissionsOf(Id));
        process = process! with { StartedAt = null };
        var launches = Open(); Launch(launches); Assert.Null(launches.PermissionsOf(Id));
    }

    [Fact]
    public void An_authenticated_file_changed_by_one_byte_or_read_under_another_host_key_is_empty()
    {
        Launch(Open());
        using var other = P256KeyPair.Generate();
        Assert.Null(new LiteLaunchLog(_ => process, root, other, log.Add).PermissionsOf(Id));
        var path = Path.Combine(root, LiteLaunchLog.FileName);
        var bytes = File.ReadAllBytes(path); bytes[^1] ^= 1; File.WriteAllBytes(path, bytes);
        Assert.Null(Open().PermissionsOf(Id));
        Assert.Equal(2, log.Count);
    }

    [Fact]
    public void An_unreadable_record_or_failed_write_grants_nothing_and_is_logged()
    {
        Directory.CreateDirectory(Path.Combine(root, LiteLaunchLog.FileName));
        var launches = Open(); Assert.Null(launches.PermissionsOf(Id));
        Launch(launches); Assert.Null(launches.PermissionsOf(Id));
        Assert.NotEmpty(log);
    }

    [Fact]
    public void The_launch_record_has_a_same_user_only_acl()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Launch(Open());
        var acl = new FileInfo(Path.Combine(root, LiteLaunchLog.FileName)).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        Assert.True(acl.AreAccessRulesProtected);
        Assert.Equal(WindowsIdentity.GetCurrent().User, acl.GetOwner(typeof(SecurityIdentifier)));
        Assert.Equal(WindowsIdentity.GetCurrent().User, Assert.Single(acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()).IdentityReference);
    }

    [Fact]
    public void An_oversized_record_is_empty()
    {
        using (var file = File.Create(Path.Combine(root, LiteLaunchLog.FileName))) { file.SetLength(1024 * 1024 + 1); }
        Assert.Null(Open().PermissionsOf(Id));
        Assert.NotEmpty(log);
    }
}
