using AgentBridge.App.Core;
using AgentBridge.Local;
using Xunit;

// U4 N4c: the committer helper's one run: admitted by its intent, it hands off from the pair serving now and commits with
// the observer's acknowledgment.
public sealed partial class SlotPreparationTests
{
    static UpdateObserver.Identity Me()
    {
        using var me = System.Diagnostics.Process.GetCurrentProcess();
        return new(me.Id, me.StartTime.ToUniversalTime().Ticks);
    }

    static readonly UpdateObserver.Identity Helper = new(900, 901);
    static readonly DateTimeOffset PairStart = new(2026, 12, 13, 11, 0, 0, TimeSpan.Zero);

    // The legacy pair serving now (root\current), as the observer's processes would find it.
    InstallProcesses ServingLegacyPair() => new(Root, () => [100], _ =>
    [
        new(100, PairStart.AddMinutes(1), Path.Combine(Root, "current", OperatingSystem.IsWindows() ? "agent-bridge-host.exe" : "agent-bridge-host")),
        new(101, PairStart, Path.Combine(Root, "current", OperatingSystem.IsWindows() ? "agent-bridge-hostw.exe" : "agent-bridge-hostw")),
    ]);

    CommitHelper.Ask Admit(SlotPointer.Target next, long generation)
    {
        new UpdateObserver(Root).Ready(Me(), Me());
        using (var held = new WriterIntent(Root, commitTime).Lock(TimeSpan.FromSeconds(5))!)
        {
            new WriterIntent(Root, commitTime).Register(held, Helper.Pid, Helper.Started, CommitTxn, generation, () => null);
        }
        return new(CommitTxn, generation, null, next);
    }

    [Fact]
    public async Task An_admitted_helper_hands_off_from_the_serving_pair_and_commits()
    {
        var next = PointerTarget("new");
        var ask = Admit(next, 1);

        Assert.Null(await new CommitHelper(Root, ServingLegacyPair(), commitTime).RunAsync(ask, Helper, _ => Me()));

        var committed = Transaction!;
        Assert.Equal((UpdateTransaction.Phase.PendingHealth, 1L, (SlotPointer.Target?)null, next),
            (committed.Phase, committed.Generation, committed.Previous, committed.Next));
        Assert.Equal(new UpdateTransaction.Pair(100, PairStart.AddMinutes(1).UtcTicks, 101, PairStart.UtcTicks), committed.OldPair);
        using var active = new SlotPointer(Root).Read()!;
        Assert.Equal((next, (long?)1), (active.Target, active.Generation));
    }

    [Fact]
    public async Task A_helper_not_named_by_an_intent_does_nothing()
    {
        var next = PointerTarget("new");
        new UpdateObserver(Root).Ready(Me(), Me());

        Assert.StartsWith("not-admitted: ", await new CommitHelper(Root, ServingLegacyPair()) { AdmissionWait = TimeSpan.FromMilliseconds(300) }
            .RunAsync(new(CommitTxn, 1, null, next), Helper, _ => Me()));
        Assert.Null(Transaction);
        Assert.False(File.Exists(HandoffFile));
    }

    [Fact]
    public async Task Without_a_serving_pair_nothing_is_handed_off()
    {
        var ask = Admit(PointerTarget("new"), 1);

        Assert.Equal("no-old-pair", await new CommitHelper(Root, new InstallProcesses(Root, () => [], _ => []), commitTime).RunAsync(ask, Helper, _ => Me()));
        Assert.False(File.Exists(HandoffFile));
        Assert.Null(Transaction);
    }

    [Fact]
    public void The_ask_travels_on_the_command_line_and_is_read_strictly()
    {
        var ask = new CommitHelper.Ask(CommitTxn, 4, 3, PointerTarget("new"));

        Assert.Equal(ask, CommitHelper.Decode(CommitHelper.Encode(ask)));
        Assert.Null(CommitHelper.Decode("not base64!"));
        Assert.Null(CommitHelper.Decode(Convert.ToBase64String("""{"Transaction":"x","Generation":1,"OldGeneration":null,"Next":{"Slot":null,"Package":"p"}}"""u8.ToArray())));
    }
}
