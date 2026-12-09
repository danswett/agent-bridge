using AgentBridge.Host;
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
        Assert.Equal(new OwnerRecord(Session, Device, Launcher, T, grant), Open().Read(Session));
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
        Assert.Null(Open().Read(Session));
        Assert.Empty(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Missing_edited_unreadable_or_wrong_key_records_never_invent_an_owner()
    {
        var store = Open();
        Assert.Null(store.Read(Session));
        store.Record(Session, Agent, T);
        using (var other = P256KeyPair.Generate()) { Assert.Null(Open(other).Read(Session)); }
        var file = Directory.GetFiles(root, "*.bin", SearchOption.AllDirectories).Single();
        var bytes = File.ReadAllBytes(file);
        bytes[^3] ^= 1;
        File.WriteAllBytes(file, bytes);
        Assert.Null(store.Read(Session));
        File.WriteAllBytes(file, bytes[32..]);
        Assert.Null(store.Read(Session));
        store.Record(Session, Agent, T);
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        { Assert.Null(store.Read(Session)); }
        Assert.Contains(logs, l => l.Contains("owner record could not be verified or read"));
    }

    [Fact]
    public void Retention_starts_at_the_first_end_not_the_last_live_observation_or_a_repeated_end()
    {
        Open().Record(Session, Agent, T);
        Open().Ended(Session, T.AddDays(30));
        Open().Ended(Session, T.AddDays(36));
        Open().Prune(T.AddDays(37).AddTicks(-1));
        Assert.Equal(T.AddDays(30), Open().Read(Session)?.EndedAt);
        Open().Prune(T.AddDays(37));
        Assert.Null(Open().Read(Session));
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
        Assert.Null(Open().Read(other));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(32)]
    [InlineData(16385)]
    public void Truncated_or_oversized_files_are_not_owners(int length)
    {
        Open().Record(Session, Agent, T);
        File.WriteAllBytes(Directory.GetFiles(root, "*.bin", SearchOption.AllDirectories).Single(), new byte[length]);
        Assert.Null(Open().Read(Session));
    }

    [Fact]
    public void A_failed_write_is_logged_and_is_never_an_in_memory_owner()
    {
        File.WriteAllText(Path.Combine(root, "owner-records"), "blocking file");
        Open().Record(Session, Agent, T);
        Assert.Null(Open().Read(Session));
        Assert.Contains("owner record could not be saved", logs);
    }
}

public sealed class OwnerRecordLaunchTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;

    [Theory]
    [InlineData("phone")]
    [InlineData("script:0123456789abcdef0123456789abcdef/dispatcher")]
    public async Task Registration_passes_only_the_authenticated_principal_not_an_owner_named_in_the_prompt(string principal)
    {
        using var key = P256KeyPair.Generate();
        var store = new OwnerRecordStore(f.Root, key, logged.Enqueue);
        DateTimeOffset? startedAt = null;
        starter.AfterStart = started => startedAt = started.StartedAt;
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
        Assert.Equal(startedAt, recorded.At);
        Assert.Null(store.Read(result.Session!));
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
