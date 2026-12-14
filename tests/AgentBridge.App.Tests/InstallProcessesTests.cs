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

    [Theory]
    [InlineData("other-launcher")]
    [InlineData("two-pairs")]
    [InlineData("no-start")]
    [InlineData("unreadable")]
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
        }

        Assert.Null(Install.PairIn(Slot));
    }

    [Theory]
    [InlineData("slot-from-root", true)]
    [InlineData("legacy", false)]
    [InlineData("slot-from-task", false)]
    [InlineData("other-start", false)]
    public void Only_a_slot_launcher_the_root_alias_started_passes_the_switch_up(string launcher, bool passes)
    {
        var pair = new UpdateTransaction.Pair(300, T.AddMinutes(2).UtcTicks, 301, T.AddMinutes(1).UtcTicks);
        chains[301] = launcher switch
        {
            "legacy" => [P(301, In("current", "agent-bridge-hostw"), 1), P(300, In("", "agent-bridge-hostw"))],
            "slot-from-task" => [P(301, In(Slot, "agent-bridge-hostw"), 1), P(300, Path.Combine(Root, "svchost.exe"))],
            "other-start" => [P(301, In(Slot, "agent-bridge-hostw"), 5), P(300, In("", "agent-bridge-hostw"))],
            _ => [P(301, In(Slot, "agent-bridge-hostw"), 1), P(300, In("", "agent-bridge-hostw"))],
        };

        Assert.Equal(passes, Install.LauncherPassesSwitch(pair));
    }
}
