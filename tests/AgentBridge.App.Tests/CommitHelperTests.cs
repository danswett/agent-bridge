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

    // Slots turned on, as a person would first: the committer publishes nothing while they are off (#7330).
    void SlotsOn()
    {
        Directory.CreateDirectory(Root);
        if (!SlotActivation.IsOn(Root)) { Assert.Null(SlotActivation.Set(Root, true, () => null)); }
    }

    CommitHelper.Ask Admit(SlotPointer.Target next, long generation)
    {
        SlotsOn();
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

    // The serving folder comes from the pointer's strict metadata only: the helper never pins or verifies the active
    // slot's payload (the committer does that under its lock), so it spends none of its writer budget on it.
    [Fact]
    public async Task The_serving_folder_is_found_without_verifying_the_active_slots_payload()
    {
        var old = PointerTarget("old");
        new SlotPointer(Root).Publish(old);
        Directory.Delete(Path.Combine(Root, old.Slot.RelativePath), recursive: true);
        var ask = Admit(PointerTarget("new"), 2);

        Assert.Equal("no-old-pair", await new CommitHelper(Root, new InstallProcesses(Root, () => [], _ => []), commitTime).RunAsync(ask, Helper, _ => Me()));
    }

    [Fact]
    public void The_ask_travels_on_the_command_line_and_is_read_strictly()
    {
        var ask = new CommitHelper.Ask(CommitTxn, 4, 3, PointerTarget("new"));

        Assert.Equal(ask, CommitHelper.Decode(CommitHelper.Encode(ask)));
        Assert.Null(CommitHelper.Decode("not base64!"));
        Assert.Null(CommitHelper.Decode(Convert.ToBase64String("""{"Transaction":"x","Generation":1,"OldGeneration":null,"Next":{"Slot":null,"Package":"p"}}"""u8.ToArray())));
    }

    // Time that moves only while the helper waits (one poll per wait it registers), so slow real work never spends its
    // writer budget in a test.
    sealed class Stepped(DateTimeOffset start) : Microsoft.Extensions.Time.Testing.FakeTimeProvider(start)
    {
        public int Timers;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref Timers);
            return timer;
        }
    }

    static async Task<T> Drive<T>(Stepped time, Task<T> run, Action<int>? atStep = null)
    {
        var (stepped, steps, watchdog) = (0, 0, System.Diagnostics.Stopwatch.StartNew());
        while (!run.IsCompleted && watchdog.Elapsed < TimeSpan.FromSeconds(60))
        {
            if (Volatile.Read(ref time.Timers) is var timers && timers > stepped)
            {
                stepped = timers;
                atStep?.Invoke(++steps);
                time.Advance(TimeSpan.FromMilliseconds(100));
            }
            await Task.Delay(1);
        }
        return await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // Admitted only after a few polls, from an active slot: it hands off from that slot's pair and commits.
    [Fact]
    public async Task A_helper_admitted_later_commits_from_the_active_slots_pair()
    {
        var old = PointerTarget("old");
        new SlotPointer(Root).Publish(old);
        var next = PointerTarget("new");
        var time = new Stepped(DateTimeOffset.UtcNow);
        SlotsOn();
        new UpdateObserver(Root).Ready(Me(), Me());
        var slot = old.Slot.RelativePath;
        var serving = new InstallProcesses(Root, () => [100], _ =>
        [
            new(100, PairStart.AddMinutes(1), Path.Combine(Root, slot, OperatingSystem.IsWindows() ? "agent-bridge-host.exe" : "agent-bridge-host")),
            new(101, PairStart, Path.Combine(Root, slot, OperatingSystem.IsWindows() ? "agent-bridge-hostw.exe" : "agent-bridge-hostw")),
        ]);
        var run = Task.Run(() => new CommitHelper(Root, serving, time).RunAsync(new(CommitTxn, 2, 1, next), Helper, _ => Me()));

        Assert.Null(await Drive(time, run, step =>
        {
            if (step != 3) { return; }
            using var held = new WriterIntent(Root, time).Lock(TimeSpan.FromSeconds(5))!;
            new WriterIntent(Root, time).Register(held, Helper.Pid, Helper.Started, CommitTxn, 2, () => null);
        }));

        var committed = new UpdateTransaction(Root, time).Read()!;
        Assert.Equal((old, next, new UpdateTransaction.Pair(100, PairStart.AddMinutes(1).UtcTicks, 101, PairStart.UtcTicks)),
            (committed.Previous, committed.Next, committed.OldPair));
        using var active = new SlotPointer(Root).Read()!;
        Assert.Equal((next, (long?)2), (active.Target, active.Generation));
    }

    // No observer says it observes the record (the default, file-based wait runs out at the writer deadline): nothing
    // moves, and the record is left aborting for the abort handoff.
    [Fact]
    public async Task Without_the_observers_acknowledgment_the_pointer_does_not_move()
    {
        var next = PointerTarget("new");
        var time = new Stepped(DateTimeOffset.UtcNow);
        SlotsOn();
        new UpdateObserver(Root).Ready(Me(), Me());
        using (var held = new WriterIntent(Root, time).Lock(TimeSpan.FromSeconds(5))!)
        {
            new WriterIntent(Root, time).Register(held, Helper.Pid, Helper.Started, CommitTxn, 1, () => null);
        }

        Assert.Equal("observer-not-acknowledged", await Drive(time, Task.Run(() => new CommitHelper(Root, ServingLegacyPair(), time).RunAsync(new(CommitTxn, 1, null, next), Helper))));
        Assert.Null(new SlotPointer(Root).Generation());
        Assert.Equal(UpdateTransaction.Phase.Aborting, new UpdateTransaction(Root, time).Read()!.Phase);
    }
}
