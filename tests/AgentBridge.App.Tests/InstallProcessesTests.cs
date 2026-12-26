using AgentBridge.App.Core;
using AgentBridge.Local;
using Xunit;

// U4 N3a: the observer finds this installation's pairs by image and parent, never by name alone.
public sealed class InstallProcessesTests
{
    static readonly string Root = Path.Combine(Path.GetTempPath(), "ab-install-root");
    static readonly DateTimeOffset T = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    const string Slot = "slots/0.2.0-abc";
    static string In(string relative, string exe) => Path.Combine(Root, relative, exe + (OperatingSystem.IsWindows() ? ".exe" : ""));
    static PeerProcess P(int id, string? image, int minutes = 0) => new(id, T.AddMinutes(minutes), image);

    readonly Dictionary<int, IReadOnlyList<PeerProcess>> chains = [];
    InstallProcesses Install => new(Root, () => [.. chains.Keys], pid => chains.GetValueOrDefault(pid) ?? []);

    void Pair(int host, int launcher, string folder, string? parent = null) => chains[host] =
        [P(host, In(folder, "agent-bridge-host"), 2), P(launcher, In(folder, "agent-bridge-hostw"), 1), P(launcher - 1, parent ?? In("", "agent-bridge-hostw"))];

    [Fact]
    public void The_pair_in_a_slot_is_its_host_and_the_launcher_beside_it()
    {
        Pair(300, 301, Slot);
        Pair(100, 101, "current");

        Assert.Equal(new UpdateTransaction.Pair(300, T.AddMinutes(2).UtcTicks, 301, T.AddMinutes(1).UtcTicks), Install.PairIn(Slot));
        Assert.Equal(new UpdateTransaction.Pair(100, T.AddMinutes(2).UtcTicks, 101, T.AddMinutes(1).UtcTicks), Install.PairIn("current"));
    }

    // Agents' sessions run the host's image as helpers (an MCP server under node, a session console under conhost):
    // their parents are no launcher, so they are neither the pair nor doubt.
    [Fact]
    public void Helpers_running_the_hosts_image_do_not_hide_the_pair()
    {
        Pair(300, 301, Slot);
        chains[400] = [P(400, In(Slot, "agent-bridge-host"), 3), P(401, Path.Combine(Root, "node", Exe("node")), 2)];
        chains[410] = [P(410, In(Slot, "agent-bridge-host"), 3), P(411, Path.Combine(Root, Exe("conhost")), 2)];

        Assert.Equal(new UpdateTransaction.Pair(300, T.AddMinutes(2).UtcTicks, 301, T.AddMinutes(1).UtcTicks), Install.PairIn(Slot));
    }

    static string Exe(string name) => name + (OperatingSystem.IsWindows() ? ".exe" : "");

    // The pair is told from the hosts alone: a launcher that cannot be read (another installation's, a shadow run) is no
    // doubt for it, though In and the root alias still count it.
    [Fact]
    public void A_launcher_that_cannot_be_read_does_not_hide_the_pair()
    {
        Pair(300, 301, Slot);
        chains[500] = [P(500, "agent-bridge-hostw")];
        var install = new InstallProcesses(Root, () => [300], pid => chains.GetValueOrDefault(pid) ?? [], () => [500]);

        Assert.Equal(new UpdateTransaction.Pair(300, T.AddMinutes(2).UtcTicks, 301, T.AddMinutes(1).UtcTicks), install.PairIn(Slot));
        Assert.Null(install.In(Slot));
        Assert.True(install.RootAliasMayRun());
    }

    [Theory]
    [InlineData("other-launcher")]
    [InlineData("two-pairs")]
    [InlineData("no-start")]
    [InlineData("unreadable")]
    [InlineData("other-extension")]
    [InlineData("bare-name")]
    [InlineData("another-host-unknown")]
    [InlineData("second-pair-without-start")]
    [InlineData("helper-parent-unreadable")]
    [InlineData("helper-without-parent")]
    [InlineData("chain-of-another-process")]
    public void Anything_it_cannot_tell_names_no_pair(string gap)
    {
        Pair(300, 301, Slot);
        switch (gap)
        {
            // A host whose parent is not the launcher beside it (started by something else).
            case "other-launcher": chains[300] = [P(300, In(Slot, "agent-bridge-host"), 2), P(301, In("current", "agent-bridge-hostw"), 1)]; break;
            case "two-pairs": Pair(310, 311, Slot); break;
            case "no-start": chains[300] = [new(300, null, In(Slot, "agent-bridge-host")), P(301, In(Slot, "agent-bridge-hostw"), 1)]; break;
            case "unreadable": chains[300] = []; break;
            case "other-extension": chains[300] = [P(300, In(Slot, "agent-bridge-host"), 2), P(301, Path.ChangeExtension(In(Slot, "agent-bridge-hostw"), ".com"), 1)]; break;
            // A failed image read falls back to a bare name; never resolved against the working folder.
            case "bare-name": chains[300] = [P(300, In(Slot, "agent-bridge-host"), 2), P(301, Path.GetFileName(In(Slot, "agent-bridge-hostw")), 1)]; break;
            // Another host whose image cannot be read might be this folder's.
            case "another-host-unknown": chains[320] = [P(320, null, 2)]; break;
            case "helper-parent-unreadable": chains[400] = [P(400, In(Slot, "agent-bridge-host"), 3), P(401, null, 2)]; break;
            case "helper-without-parent": chains[400] = [P(400, In(Slot, "agent-bridge-host"), 3)]; break;
            case "chain-of-another-process": chains[300] = [P(999, In(Slot, "agent-bridge-host"), 2), P(301, In(Slot, "agent-bridge-hostw"), 1)]; break;
            case "second-pair-without-start": chains[310] = [P(310, In(Slot, "agent-bridge-host"), 2), new(311, null, In(Slot, "agent-bridge-hostw"))]; break;
        }

        Assert.Null(Install.PairIn(Slot));
    }

    [Theory]
    [InlineData("slot-from-root", true)]
    [InlineData("legacy", false)]
    [InlineData("slot-from-task", false)]
    [InlineData("other-start", false)]
    [InlineData("bare-root", false)]
    [InlineData("another-process", false)]
    public void Only_a_slot_launcher_the_root_alias_started_passes_the_switch_up(string launcher, bool passes)
    {
        var pair = new UpdateTransaction.Pair(300, T.AddMinutes(2).UtcTicks, 301, T.AddMinutes(1).UtcTicks);
        chains[301] = launcher switch
        {
            "legacy" => [P(301, In("current", "agent-bridge-hostw"), 1), P(300, In("", "agent-bridge-hostw"))],
            "slot-from-task" => [P(301, In(Slot, "agent-bridge-hostw"), 1), P(300, Path.Combine(Root, "svchost.exe"))],
            "other-start" => [P(301, In(Slot, "agent-bridge-hostw"), 5), P(300, In("", "agent-bridge-hostw"))],
            "another-process" => [P(399, In(Slot, "agent-bridge-hostw"), 1), P(300, In("", "agent-bridge-hostw"))],
            "bare-root" => [P(301, In(Slot, "agent-bridge-hostw"), 1), P(300, Path.GetFileName(In("", "agent-bridge-hostw")))],
            _ => [P(301, In(Slot, "agent-bridge-hostw"), 1), P(300, In("", "agent-bridge-hostw"))],
        };

        Assert.Equal(passes, Install.LauncherPassesSwitch(pair));
    }

    // #9650 IFRH6: a walk stopped at a parent it could not read (Linux hidepid) leaves only the launcher, read in part: who
    // started it is unknown, never a known absence of the root alias; nor is a host read so a helper.
    [Fact]
    public void A_chain_read_in_part_tells_no_root_alias_and_no_helper()
    {
        var launcher = P(301, In(Slot, "agent-bridge-hostw"), 1);
        var host = P(400, In(Slot, "agent-bridge-host"), 3);
        var read = new Dictionary<int, ProcessAncestry> { [301] = new([launcher], false), [400] = new([host], false) };
        var install = new InstallProcesses(Root, () => [400], pid => InstallProcesses.Chain(read[pid]), () => [301]);

        Assert.Equal((false, (PeerProcess?)null), install.RootAliasAbove(launcher));
        Assert.Null(install.In(Slot));
        Assert.Null(install.PairIn(Slot));
        Assert.Equal((true, (PeerProcess?)null), new InstallProcesses(Root, () => [], pid => InstallProcesses.Chain(new([launcher], true))).RootAliasAbove(launcher));
    }
}

[CollectionDefinition("working-folder", DisableParallelization = true)]
public sealed class WorkingFolderCollection;

// A failed image read falls back to a bare name, which would resolve against the observer's own working folder: with
// that folder set to the installation, it still never counts.
[Collection("working-folder")]
public sealed class InstallProcessesWorkingFolderTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("ab-install-cwd-").FullName;
    readonly string before = Environment.CurrentDirectory;
    static readonly DateTimeOffset T = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    static string Exe(string name) => name + (OperatingSystem.IsWindows() ? ".exe" : "");

    public void Dispose()
    {
        Environment.CurrentDirectory = before;
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public void A_bare_image_name_never_resolves_against_the_working_folder()
    {
        var slot = Directory.CreateDirectory(Path.Combine(root, "slots", "0.2.0-abc")).FullName;
        var chains = new Dictionary<int, IReadOnlyList<PeerProcess>>
        {
            [300] = [new(300, T.AddMinutes(2), Path.Combine(slot, Exe("agent-bridge-host"))), new(301, T.AddMinutes(1), Exe("agent-bridge-hostw"))],
            [301] = [new(301, T.AddMinutes(1), Path.Combine(slot, Exe("agent-bridge-hostw"))), new(299, T, Exe("agent-bridge-hostw"))],
        };
        var install = new InstallProcesses(root, () => [300], pid => chains[pid]);

        Environment.CurrentDirectory = slot;
        Assert.Null(install.PairIn("slots/0.2.0-abc"));
        Environment.CurrentDirectory = root;
        Assert.False(install.LauncherPassesSwitch(new(300, T.AddMinutes(2).UtcTicks, 301, T.AddMinutes(1).UtcTicks)));
    }
}

