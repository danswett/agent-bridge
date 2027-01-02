using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.App.Core;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Local;
using AgentBridge.Local.Updates;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Xunit;

namespace AgentBridge.App.Tests;

// #6527 slice b: the supervisor's real IHostProcesses, with the OS behind SupervisorHosts.Machine.
public sealed class SupervisorHostsTests : IDisposable
{
    const string Sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    static readonly string HostImage = OperatingSystem.IsWindows() ? "agent-bridge-host.exe" : "agent-bridge-host";
    static readonly DateTimeOffset At = new(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);
    static readonly long Ticks = HostStart.Of(At.UtcDateTime);
    readonly string root = Path.Combine(Path.GetTempPath(), "ab-supervisor-hosts-" + Guid.NewGuid().ToString("N"));
    readonly VersionRef v2 = new("1.2.0", $"slots/1.2.0-{Sha}", Sha);
    readonly HostSeen host;
    readonly List<NativeHostProcesses.Observed> running = [];
    readonly List<ProcessStartInfo> started = [];
    readonly HashSet<int> elsewhere = [];
    Pipe? pipe;

    public SupervisorHostsTests() => host = new("work", 42, Ticks, v2.Version, v2.Folder);

    public void Dispose()
    {
        foreach (var dir in new[] { root, root + "-outside" }) { if (Directory.Exists(dir)) { Directory.Delete(dir, recursive: true); } }
    }

    SupervisorHosts Hosts() => new(root, new(() => running, (_, _) => true, (_, _) => true, info => { started.Add(info); return (42, Ticks); },
        (_, _) => pipe is { } p ? Task.FromResult<IClientChannel>(p) : throw new HostNotRunningException("no host"), elsewhere.Contains), _ => { });

    static HostProof Proof(int pid, long start, string profile) =>
        new("1.2.0", $"slots/1.2.0-{Sha}", profile, pid, start, At, true, true, true, true, RelayState.Connected, 0, 0, []);

    string Folder(params string[] parts)
    {
        var folder = Path.Combine([root, .. parts]);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, HostImage), "");
        return folder;
    }

    NativeHostProcesses.Observed Seen(int pid, string folder, string? arguments, DateTimeOffset? at = null) =>
        new(pid, Path.Combine(folder, HostImage), arguments is null ? null : $"\"{Path.Combine(folder, HostImage)}\" {arguments}", at ?? At);

    [Fact]
    public void The_running_hosts_are_this_installations_serving_hosts_each_by_pid_and_exact_start()
    {
        string slot = Path.Combine(root, "slots", $"1.2.0-{Sha}"), current = Path.Combine(root, "current");
        running.AddRange([Seen(10, slot, "serve --profile work"), Seen(11, current, "serve"), Seen(12, current, "mcp"),
            Seen(13, current, "keeper --session s1"), Seen(14, Path.Combine(root + "-other", "current"), "serve --profile work")]);

        Assert.Equal([new HostSeen("work", 10, Ticks, "1.2.0", v2.Folder), new HostSeen("default", 11, Ticks, null, "current")], Hosts().Running()!);
    }

    // A host whose image cannot be read may be this installation's: doubt, not a miss.
    [Theory]
    [InlineData("start")]
    [InlineData("command line")]
    [InlineData("image")]
    public void A_host_that_cannot_be_read_whole_makes_the_list_unknown_not_empty(string unread)
    {
        var seen = Seen(10, Path.Combine(root, "current"), unread == "command line" ? null : "serve");
        running.Add(unread switch { "start" => seen with { StartedAt = null }, "image" => seen with { Image = null }, _ => seen });

        Assert.Null(Hosts().Running());
    }

    // An installation is one user's (LocalAppData): a host in another Windows session is not this one's, read or not.
    [Fact]
    public void A_host_whose_image_cannot_be_read_in_another_session_is_not_this_installations()
    {
        running.AddRange([Seen(10, Path.Combine(root, "current"), "serve"), Seen(20, Path.Combine(root, "current"), "serve") with { Image = null }]);
        elsewhere.Add(20);

        Assert.Equal([new HostSeen("default", 10, Ticks, null, "current")], Hosts().Running()!);
    }

    [Fact]
    public void A_host_is_started_from_its_version_folder_for_its_profile_and_named_by_pid_and_start()
    {
        var folder = Folder("slots", $"1.2.0-{Sha}");

        Assert.Equal(host, Hosts().Start("work", v2));

        var info = Assert.Single(started);
        Assert.Equal((Path.Combine(folder, HostImage), folder), (info.FileName, info.WorkingDirectory));
        Assert.Equal(["serve", "--profile", "work"], info.ArgumentList);
    }

    // Each has a host image where the path leads: only the guard stops it.
    [Theory]
    [InlineData("work", "current")]
    [InlineData("work", "outside")]
    [InlineData("../work", "slot")]
    [InlineData("work", "missing")]
    public void No_host_is_started_but_a_profiles_from_a_version_folder_of_this_installation(string profile, string where)
    {
        Folder("current");
        Folder("slots", $"1.2.0-{Sha}");
        Directory.CreateDirectory(root + "-outside");
        File.WriteAllText(Path.Combine(root + "-outside", HostImage), "");
        var version = where switch
        {
            "current" => v2 with { Folder = "current" },
            "outside" => v2 with { Folder = $"../{Path.GetFileName(root)}-outside" },
            "missing" => new VersionRef("1.3.0", $"slots/1.3.0-{Sha}", Sha),
            _ => v2,
        };

        Assert.Null(Hosts().Start(profile, version));
        Assert.Empty(started);
    }

    [Theory]
    [InlineData(0, 0, "work", true)]
    [InlineData(1, 0, "work", false)]
    [InlineData(0, 1, "work", false)]
    [InlineData(0, 0, "play", false)]
    public async Task A_proof_on_the_pipe_counts_only_from_that_exact_process_of_that_profile(int otherPid, long laterStart, string profile, bool counts)
    {
        pipe = new(_ => Proof(42 + otherPid, Ticks + laterStart, profile));

        Assert.Equal(counts, await Hosts().ReadProof(host, default) is { Serving: true });
    }

    [Fact]
    public async Task A_host_without_host_proof_on_its_pipe_is_read_from_its_own_proof_file()
    {
        Directory.CreateDirectory(root);
        pipe = new(op => throw new HostErrorException($"unknown op {op}"));
        Assert.Null(await Hosts().ReadProof(host, default));

        Assert.True(InstallStateFile.WriteProof(root, Proof(42, Ticks + 1, "work")));   // an earlier host's, with the same pid
        Assert.Null(await Hosts().ReadProof(host, default));

        // Another profile's proof of this very process, under this profile's name: not this host's.
        File.WriteAllText(InstallStateFile.ProofPath(root, "work")!, JsonSerializer.Serialize(Proof(42, Ticks, "play"), ProtocolJson.Options));
        Assert.Null(await Hosts().ReadProof(host, default));

        Assert.True(InstallStateFile.WriteProof(root, Proof(42, Ticks, "work")));
        Assert.True((await Hosts().ReadProof(host, default))?.Serving);
    }

    [Fact]
    public async Task The_hand_over_is_asked_only_of_the_host_that_proved_on_that_connection_that_it_is_this_one()
    {
        pipe = new(op => op == HostUpdateOps.Proof ? Proof(43, Ticks, "work") : new { leaving = true, withinMs = 2500 });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Hosts().AskHandOver(host, default));
        Assert.Equal([HostUpdateOps.Proof], pipe.Asked);

        pipe = new(op => op == HostUpdateOps.Proof ? Proof(42, Ticks, "work") : new { leaving = true, withinMs = 2500 });
        await Hosts().AskHandOver(host, default);
        Assert.Equal([HostUpdateOps.Proof, SupervisorHosts.HandOverOp], pipe.Asked);
    }

    // HostSwitcher ends it 3 s after the ask whatever the ask did; a host that did not say it is leaving is not said to be.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_host_without_the_hand_over_or_not_leaving_is_not_taken_to_be_leaving(bool unknownOp)
    {
        pipe = new(op => op == HostUpdateOps.Proof ? Proof(42, Ticks, "work") : unknownOp ? throw new HostErrorException($"unknown op {op}") : new { leaving = false });

        await Assert.ThrowsAsync(unknownOp ? typeof(HostErrorException) : typeof(InvalidOperationException), () => Hosts().AskHandOver(host, default));
    }

    [WindowsFact("a real process, looked at and ended by its exact start")]
    [Trait("Category", "Process")]
    public void A_real_process_is_alive_and_ended_only_by_its_exact_start()
    {
        using var p = Process.Start(new ProcessStartInfo("ping", ["-n", "60", "127.0.0.1"]) { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            var start = HostStart.Of(p.StartTime);
            Assert.Equal(((bool?)true, (bool?)false), (SupervisorHosts.Runs(p.Id, start), SupervisorHosts.Runs(p.Id, start + 1)));
            Assert.True(SupervisorHosts.Kill(p.Id, start + 1));   // that process is gone; this pid is another's
            Assert.False(p.HasExited);
            Assert.True(SupervisorHosts.Kill(p.Id, start));
            Assert.True(p.HasExited);
            Assert.False(SupervisorHosts.Runs(p.Id, start));
        }
        finally { if (!p.HasExited) { p.Kill(); } }
    }

    sealed class Pipe(Func<string, object> answer) : IClientChannel
    {
        public readonly List<string> Asked = [];
        public string PeerId => "host";
        public string PeerName => "host";
        public string PeerKind => "host";
        public bool IsOpen => true;
        public Task Closed => Task.CompletedTask;
        public Exception? CloseReason => null;
        public ChannelReader<ChannelEvent> Events => Channel.CreateUnbounded<ChannelEvent>().Reader;

        public Task<JsonElement> RequestAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null)
        {
            Asked.Add(op);
            return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true, result = answer(op) }, ProtocolJson.Options));
        }

        public async Task<(JsonElement Response, long EventsBefore)> RequestOrderedAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default,
            Action<JsonElement>? progress = null) => (await RequestAsync(op, data, timeout, ct, progress), -1);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => default;
    }
}
