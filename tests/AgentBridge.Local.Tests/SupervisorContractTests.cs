using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Local.Supervisor;
using AgentBridge.Local.Updates;
using AgentBridge.Protocol;
using Xunit;

// The app<->supervisor contract (docs/protocol/v1-supervisor.md, #8401 S1): its names, the tolerant status
// reader and who may call what.
public class SupervisorContractTests
{
    static readonly string Root = Path.Combine(Path.GetTempPath(), "ab-sup-root");
    static readonly string Slot = Path.Combine(Root, "app-1.2.3");

    [Fact]
    public void Names_are_per_user_and_root_and_never_a_hosts()
    {
        var a = SupervisorContract.Endpoint(Root, "S-1-5-21-1");
        if (OperatingSystem.IsWindows()) { Assert.Equal(a.Address, SupervisorContract.Endpoint(Root.ToUpperInvariant() + Path.DirectorySeparatorChar, "S-1-5-21-1").Address); }
        Assert.NotEqual(a.Address, SupervisorContract.Endpoint(Root, "S-1-5-21-2").Address);
        Assert.NotEqual(a.Address, SupervisorContract.Endpoint(Root + "2", "S-1-5-21-1").Address);
        Assert.NotEqual(a.Address, LocalEndpoint.For(Root).Address);
        Assert.StartsWith(@"Local\AgentBridge.Supervisor.S-1-5-21-1.", SupervisorContract.MutexName(Root, "S-1-5-21-1"));
        Assert.NotEqual(SupervisorContract.MutexName(Root, "S-1-5-21-1"), SupervisorContract.MutexName(Root + "2", "S-1-5-21-1"));
    }

    [Fact]
    public void Status_round_trips_and_ignores_what_it_does_not_know()
    {
        var status = new SupervisorStatus
        {
            Current = "1.2.3", Phase = SupervisorPhase.UpToDate, When = "now",
            Hosts = [new SupervisorHost("default", SupervisorHostState.Running) { Pid = 42 }],
            AppDue = new SupervisorAppDue("1.2.4", Slot),
        };
        var read = SupervisorContract.ReadStatus(JsonSerializer.SerializeToElement(status, ProtocolJson.Options));
        Assert.NotNull(read);
        Assert.Equal("1.2.3", read.Current);
        Assert.Equal(42, read.Hosts.Single().Pid);
        Assert.Equal("1.2.4", read.AppDue!.Version);

        var later = JsonDocument.Parse("""{"v":2,"phase":"somethingNew","when":"now","extra":{"a":1},"hosts":[{"profile":"p","state":"sleeping","future":1},{"state":"running"}]}""").RootElement;
        var tolerant = SupervisorContract.ReadStatus(later)!;
        Assert.Equal(SupervisorPhase.Unknown, tolerant.Phase);
        // A host with no profile names nothing, so it is dropped; an unknown state is Unknown.
        Assert.Equal(SupervisorHostState.Unknown, Assert.Single(tolerant.Hosts).State);
    }

    [Theory]
    [InlineData("""{"phase":"upToDate"}""")]
    [InlineData("""{"v":0,"phase":"upToDate"}""")]
    [InlineData("""{"v":"1"}""")]
    [InlineData("""[1]""")]
    [InlineData("""{"v":1,"hosts":7}""")]
    [InlineData("""{"v":1,"nextAt":"not a time"}""")]
    [InlineData("""{"v":1,"hosts":[{"profile":"a","startedAt":"2026-13-45"}]}""")]
    public void A_status_without_a_version_or_with_a_wrong_shape_is_none(string json) =>
        Assert.Null(SupervisorContract.ReadStatus(JsonDocument.Parse(json).RootElement));

    [Fact]
    public void A_hosts_supervisor_is_its_roots_stable_launcher_and_only_while_the_root_names_it()
    {
        var root = Directory.CreateTempSubdirectory("ab-sup-img-").FullName;
        try
        {
            var current = Directory.CreateDirectory(Path.Combine(root, "current")).FullName;
            var slot = Directory.CreateDirectory(Path.Combine(root, "slots", "0.1.2-ab")).FullName;
            File.WriteAllText(Path.Combine(root, "Update.exe"), "");
            File.WriteAllText(Path.Combine(root, UpdateOwner.FileName), """{"Owner":"app"}""");
            Assert.Null(SupervisorContract.Image(current));

            File.WriteAllText(Path.Combine(root, UpdateOwner.FileName), """{"Owner":"supervisor"}""");
            var expected = Path.Combine(root, SupervisorContract.Launcher);
            Assert.Equal(expected, SupervisorContract.Image(current));
            Assert.Equal(expected, SupervisorContract.Image(slot));
            Assert.Null(SupervisorContract.Image(root));
            File.Delete(Path.Combine(root, "Update.exe"));
            Assert.Null(SupervisorContract.Image(current));
        }
        finally { Directory.Delete(root, true); }
    }

    static PipePeer Peer(params string[] images) =>
        new(10, "S-1-5-21-1", false, "x") { Ancestry = new([.. images.Select((image, i) => new PeerProcess(10 + i, null, image))], Complete: true) };

    static string? Refusal(string op, PipePeer peer, params KnownProcess[] agents) =>
        SupervisorCallers.Refusal(op, peer, Root, [Slot], () => agents);

    [Fact]
    public void Reads_are_for_any_process_of_the_user_and_control_only_for_the_installed_app_or_host()
    {
        var stranger = Peer(@"C:\tools\other.exe", @"C:\Windows\explorer.exe");
        Assert.Null(Refusal(SupervisorContract.Status, stranger));
        Assert.Null(Refusal(SupervisorContract.Watch, stranger));
        Assert.Contains("only the Slipgates app or host", Refusal(SupervisorContract.HostStop, stranger));

        Assert.Null(Refusal(SupervisorContract.HostStop, Peer(Path.Combine(Slot, "AgentBridge.exe"), @"C:\Windows\explorer.exe")));
        Assert.Null(Refusal(SupervisorContract.InstallNow, Peer(Path.Combine(Slot, "agent-bridge-host.exe"))));
        Assert.Null(Refusal(SupervisorContract.AppHere, Peer(Path.Combine(Root, "AgentBridge.exe"))));
        // Another installation's app, a folder the pointer does not name, and a look-alike name are strangers.
        Assert.NotNull(Refusal(SupervisorContract.HostStop, Peer(Path.Combine(Root + "2", "app-1.2.3", "AgentBridge.exe"))));
        Assert.NotNull(Refusal(SupervisorContract.HostStop, Peer(Path.Combine(Root, "app-0.9", "AgentBridge.exe"))));
        Assert.NotNull(Refusal(SupervisorContract.HostStop, Peer(Path.Combine(Slot, "AgentBridge.exe.bak"))));
    }

    [Fact]
    public void Control_is_refused_inside_an_agent_session_or_an_untraced_tree_and_unknown_ops_are_refused()
    {
        var app = Path.Combine(Slot, "AgentBridge.exe");
        Assert.Contains("copilot", Refusal(SupervisorContract.HostRestart, Peer(app, @"C:\bin\copilot.exe")));
        Assert.Contains("pid 11", Refusal(SupervisorContract.HostRestart, Peer(app, @"C:\bin\node.exe"), new KnownProcess(11, null, "a claude session")));
        var untraced = Peer(app) with { Ancestry = new([new PeerProcess(10, null, app)], Complete: false) };
        Assert.NotNull(Refusal(SupervisorContract.HostStart, untraced));
        Assert.NotNull(Refusal(SupervisorContract.HostStart, new PipePeer(10, "S-1-5-21-1", false, "x")));
        // Reads stay open to the user's agents: status is what they may see of a machine.
        Assert.Null(Refusal(SupervisorContract.Status, Peer(@"C:\bin\copilot.exe")));
        Assert.Contains("does not know", Refusal("host.delete", Peer(app)));
    }
}
