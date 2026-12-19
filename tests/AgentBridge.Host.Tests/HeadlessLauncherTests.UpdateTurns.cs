using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Host;
using Xunit;

// Owner, Dec 18: an update restarts the host over a headless session's running turn. On Dec 18 a machine whose sessions were all headless
// and working could not update all day: the host's stop was refused whenever any keeper's session was in a turn, and one always was.
public sealed partial class HeadlessLauncherTests
{
    // A named session whose keeper is connected; with a turn: an operation claimed for dispatch (what SuspendAll called busy), and the
    // keeper's report of it.
    async Task<(Guid Key, Guid Nonce, string Session, Guid? Op, KeeperChannelsTests.Chan Channel)> Connected(HeadlessLauncher headless, string? turn)
    {
        var (key, nonce, launching) = await Begin(headless);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        await launching;
        var channel = new KeeperChannelsTests.Chan();
        headless.Channels.Registered(key, channel);
        if (turn is null) { return (key, nonce, session, null, channel); }
        var bytes = System.Text.Encoding.UTF8.GetBytes("work");
        var op = Guid.NewGuid();
        Assert.NotNull(Store()!.Admit(Envelope.Create(new(1, op, "acct", new(session, AddressMode.SuccessorAllowed, null), Guid.NewGuid(), 1, 1, Verb.Append,
            MessageClass.Normal, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)),
            bytes, DateTimeOffset.UtcNow, null, "c", null, null), new(OriginKind.Agent, "local", "peer"))).Receipt);
        var queued = Store()!.Outcome(op)!.Value;
        Assert.Null(Store()!.Transition(op, queued.Revision, queued.Receipt.Uncertain(InboxHost.Dispatching)));
        headless.Channels.Report(channel, JsonSerializer.SerializeToElement(new { request = key.ToString("D"), turn, since = DateTimeOffset.UtcNow.ToString("O"), held = 0, urgent = 0 }), DateTimeOffset.UtcNow);
        return (key, nonce, session, op, channel);
    }

    // The receipt of a turn in flight, exactly as its keeper left it: a claim, never processed, never settled from the host's side.
    void StillTheKeepersClaim(Guid op) =>
        Assert.Equal((ReceiptState.Queued, true, InboxHost.Dispatching), (Store()!.Outcome(op)!.Value.Receipt.State, Store()!.Outcome(op)!.Value.Receipt.Reconciling, Store()!.Outcome(op)!.Value.Receipt.Reason));

    [Fact]
    public async Task An_update_leaves_keepers_running_in_a_turn_or_not_refuses_nothing_and_keeps_which_turns_were_open()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var lines = new List<string>();
        var headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, log: lines.Add) { KeeperCheck = TimeSpan.FromMilliseconds(10) });
        // Where the keepers run is looked at: these run from the runtime copy, outside the installation.
        headless.InPackage = _ => false;
        var working = await Connected(headless, "t7");
        var idle = await Connected(headless, null);

        var suspension = await headless.SuspendForUpdateAsync();

        Assert.NotNull(suspension);
        Assert.Equal((0, true), (suspension.Ended.Count, suspension.Complete));
        Assert.Empty(working.Channel.Sent);
        Assert.Empty(idle.Channel.Sent);
        Assert.Equal((true, true), (Store()!.Launch(working.Key)!.Registered, Store()!.Launch(idle.Key)!.Registered));
        Assert.Empty(headless.Suspended());
        StillTheKeepersClaim(working.Op!.Value);
        // Each keeper is kept with the process it is; only the one in a turn has a turn.
        var kept = JsonSerializer.Deserialize<List<UpdateTurn>>(File.ReadAllText(Path.Combine(root, UpdateTurns.FileName)))!;
        Assert.Equal(new[] { (working.Key, working.Session, "t7", Store()!.Launch(working.Key)!.Keeper), (idle.Key, idle.Session, null, Store()!.Launch(idle.Key)!.Keeper) }.OrderBy(t => t.Key),
            kept.Select(t => (t.Request, t.Session, t.Turn, t.Keeper)).OrderBy(t => t.Request));
        Assert.Contains(lines, l => l.StartsWith("leaving 2 headless keeper(s) running across the update, 1 session(s) in a turn", StringComparison.Ordinal) && l.Contains(working.Session[..8], StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("not stopping", StringComparison.Ordinal));

        // The stop given back: the host stays, so there is nothing for a next host to say.
        headless.UpdateAbandoned();
        Assert.False(File.Exists(Path.Combine(root, UpdateTurns.FileName)));
    }

    // The one keeper an update cannot leave: it runs from the installation (the runtime copy was not available when it started), so the
    // update would end it, and a registered row whose keeper is gone is resumed by nothing. It is suspended and asked to end though it is in
    // a turn, so the new host resumes its session; the turn's receipt is left as it is. One whose program cannot be read is treated so too.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_keeper_that_runs_from_the_installation_is_suspended_over_its_turn_and_resumed_never_refused(bool reached)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        headless.InPackage = _ => true;
        var working = await Connected(headless, "t7");
        if (!reached) { headless.Channels.Registered(working.Key, new KeeperChannelsTests.Chan { Fails = new IOException("pipe broken") }); }

        var suspension = await headless.SuspendForUpdateAsync();

        Assert.NotNull(suspension);
        Assert.True(suspension.Complete);
        Assert.Equal([Keeper], suspension.Ended);
        Assert.True(Store()!.Launch(working.Key)!.Suspended);
        Assert.Equal(reached ? new[] { "keeper.end" } : Array.Empty<string>(), working.Channel.Sent);
        Assert.Equal(working.Key, Assert.Single(headless.Suspended()).Key);
        StillTheKeepersClaim(working.Op!.Value);
    }

    // The host after the update: a keeper the last host started registers again with its request and nonce and is taken back, its
    // session named again; nothing is spawned for it and its turn's receipt is not touched. What the last host kept is said once.
    // Review of #8396: "the turn went on" was said for any connection under the launch, so a keeper ended and resumed for the update
    // (the same launch, another process) falsely produced it. It is said only for the same keeper process; a resumed session is said to
    // be resumed, its turn not carried over; a keeper that is gone (in a turn or not) is said to be not running, to be resumed from Launch.
    [Fact]
    public async Task The_next_host_says_once_what_became_of_each_keeper_and_that_a_turn_went_on_only_for_the_same_keeper()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var before = Open();
        var (back, gone, other, paused) = (await Connected(before, "t7"), await Connected(before, "t9"), await Connected(before, "t3"), await Connected(before, "t5"));
        var (idleGone, idleBack) = (await Connected(before, null), await Connected(before, null));
        // A capture showed "the turn went on" said from the reconnect alone. Of a keeper that is back, only what it then reports is said:
        // `back` reports its turn still open, `ended` reports none, `quiet` reports nothing before the notice.
        var (ended, quiet, failed) = (await Connected(before, "t2"), await Connected(before, "t4"), await Connected(before, "t6"));
        Assert.NotNull(await before.SuspendForUpdateAsync());
        var started = spawned.Count;
        // `other` is recorded as another process than the one that registers below; `paused` was suspended for the update.
        UpdateTurns.Write(root, [.. UpdateTurns.Take(root, _ => { })!.Select(t => t.Request == other.Key ? t with { Keeper = "1:1" } : t)], _ => { });
        Assert.Equal(paused.Key, Assert.Single(Store()!.SuspendAll([(paused.Key, Store()!.Launch(paused.Key)!.Keeper!)], overTurns: true).Suspended));
        // Review of #8396 (Q2): a suspended row was said resumed with no keeper loading it; it is said not yet resumed, and a failed resume failed.
        Assert.Single(Store()!.SuspendAll([(failed.Key, Store()!.Launch(failed.Key)!.Keeper!)], overTurns: true).Suspended);
        var fresh = Guid.NewGuid();
        Assert.True(Store()!.Resume(failed.Key, fresh) && Store()!.FailResume(failed.Key, fresh));

        var lines = new List<string>();
        var said = new List<(UpdateTurn Turn, KeeperFate Fate, string What)>();
        var after = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, log: lines.Add)
        { KeeperCheck = TimeSpan.FromMilliseconds(10), CameBackWithin = TimeSpan.FromMilliseconds(200) });
        after.TurnsAcrossUpdate = said.AddRange;
        foreach (var again in new[] { back, other, idleBack, ended, quiet })
        {
            Assert.Null(await after.Registration()!.RegisterAsync(again.Key, again.Nonce, Keeper));
            Assert.Null(after.Launch()!.CommitSession(again.Key, Keeper.Identity, again.Session));
            var over = new KeeperChannelsTests.Chan();
            after.Channels.Registered(again.Key, over);
            if (again.Key == quiet.Key) { continue; }
            var turn = again.Key == back.Key ? "t7" : again.Key == other.Key ? "t3" : null;
            after.Channels.Report(over, JsonSerializer.SerializeToElement(new { request = again.Key.ToString("D"), turn, since = turn is null ? null : DateTimeOffset.UtcNow.ToString("O"), held = 0, urgent = 0 }), DateTimeOffset.UtcNow);
        }

        await after.ReportUpdateTurnsAsync(CancellationToken.None);

        Assert.Equal(new[] { (back.Session, KeeperFate.Same), (ended.Session, KeeperFate.Same), (quiet.Session, KeeperFate.Same), (gone.Session, KeeperFate.Gone), (other.Session, KeeperFate.Resumed),
            (paused.Session, KeeperFate.Resuming), (failed.Session, KeeperFate.Failed), (idleGone.Session, KeeperFate.Gone) }.Order(), said.Select(t => (t.Turn.Session, t.Fate)).Order());
        Assert.Contains(lines, l => l.Contains($"session {paused.Session[..8]} had turn t5 running", StringComparison.Ordinal) && l.EndsWith("its session has not been resumed yet; the turn that was running did not carry over, and its outcome is unknown", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains($"session {failed.Session[..8]} had turn t6 running", StringComparison.Ordinal) && l.EndsWith("its session could not be resumed; the turn's outcome is unknown", StringComparison.Ordinal));
        string Line(string session, string turn) => Assert.Single(lines, l => l.StartsWith($"[keeper-update-turn] session {session[..8]} had turn {turn} running when the host restarted for the update: ", StringComparison.Ordinal));
        Assert.EndsWith(": its keeper is connected again; the turn that was running is still open", Line(back.Session, "t7"), StringComparison.Ordinal);
        Assert.EndsWith(": its keeper is connected again; the turn that was running has since ended", Line(ended.Session, "t2"), StringComparison.Ordinal);
        Assert.EndsWith(": its keeper is connected again; it has not yet reported whether the turn that was running is still open", Line(quiet.Session, "t4"), StringComparison.Ordinal);
        Assert.DoesNotContain(lines, l => l.Contains("went on", StringComparison.Ordinal));
        Assert.Equal(said.Single(t => t.Turn.Session == back.Session).What, Line(back.Session, "t7")[(Line(back.Session, "t7").IndexOf("update: ", StringComparison.Ordinal) + 8)..]);
        Assert.Contains(lines, l => l.Contains($"session {other.Session[..8]} had turn t3 running", StringComparison.Ordinal) && l.Contains("was resumed under a new keeper; the turn that was running did not carry over, and its outcome is unknown", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains($"session {gone.Session[..8]} had turn t9 running", StringComparison.Ordinal) && l.Contains("the session is not running, the turn's outcome is unknown; resume it from Launch", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains($"session {idleGone.Session[..8]} had no turn running", StringComparison.Ordinal) && l.Contains("the session is not running; resume it from Launch", StringComparison.Ordinal));
        Assert.Equal(started, spawned.Count);
        StillTheKeepersClaim(back.Op!.Value);
        StillTheKeepersClaim(gone.Op!.Value);
        Assert.True(Store()!.Launch(gone.Key)!.Registered);

        // What a keeper reported counts for the connection it reported over: on a new one, nothing is known until it reports again.
        Assert.True(after.Channels.Heard(back.Key));
        after.Channels.Registered(back.Key, new KeeperChannelsTests.Chan());
        Assert.False(after.Channels.Heard(back.Key));

        said.Clear();
        await after.ReportUpdateTurnsAsync(CancellationToken.None);
        Assert.Empty(said);
        Assert.False(File.Exists(Path.Combine(root, UpdateTurns.FileName)));
    }

    // Review of #8396. A record left by an earlier stop is replaced even when this stop has no keeper to keep. One that cannot be read,
    // or is larger than this host would write, is no record (it only ever makes a notice), and is not left to be tried again. What a
    // record holds is said in a log and a notice, so only plain id characters of it are kept.
    [Fact]
    public async Task A_stale_oversized_or_unreadable_record_says_nothing_and_what_a_record_holds_is_made_plain()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var path = Path.Combine(root, UpdateTurns.FileName);
        UpdateTurns.Write(root, [new(Guid.NewGuid(), "left-by-an-earlier-stop", "t1")], _ => { });
        Assert.NotNull(await Open().SuspendForUpdateAsync());
        Assert.False(File.Exists(path));

        foreach (var bad in new[] { "{ not json", "[" + new string(' ', UpdateTurns.MaxBytes) + "]" })
        {
            File.WriteAllText(path, bad);
            Assert.Null(UpdateTurns.Take(root, _ => { }));
            Assert.False(File.Exists(path));
        }
        var id = Guid.NewGuid();
        File.WriteAllText(path, JsonSerializer.Serialize(new object[] { new { Request = id, Session = "s-1\r\n[keeper-turn] forged", Turn = "t7\u001b[31m " + new string('x', 200) }, new { Request = id, Session = "\n", Turn = "t" } }));
        var read = Assert.Single(UpdateTurns.Take(root, _ => { })!);
        Assert.Equal(("s-1keeper-turnforged", "t731m" + new string('x', 59)), (read.Session, read.Turn));
    }

    // Review of #8396: only the host's own payload folder was looked at. What an update removes or replaces is every payload of the
    // installation: <root>\current and all of <root>\slots, found from the host's own folder. The rest of <root> is not: the runtime
    // copy keepers are meant to run from may be beside them under the same root. With no such layout, the host's own folder alone.
    [Theory]
    [InlineData(@"C:\apps\bridge\slots\0.1.2-a\agent-bridge-host.exe", @"C:\apps\bridge\slots\0.1.2-a", true)]   // the host's own slot
    [InlineData(@"C:\apps\bridge\slots\0.1.1-b\agent-bridge-host.exe", @"C:\apps\bridge\slots\0.1.2-a\", true)]  // an older slot
    [InlineData(@"C:\apps\bridge\current\agent-bridge-host.exe", @"C:\apps\bridge\slots\0.1.2-a", true)]         // current beside the slots
    [InlineData(@"C:\apps\bridge\slots\0.1.1-b\agent-bridge-host.exe", @"C:\apps\bridge\current", true)]         // a slot beside current
    [InlineData(@"C:\apps\bridge\session-console\1\agent-bridge-host.exe", @"C:\apps\bridge\current", false)]    // the runtime copy under the root
    [InlineData(@"C:\apps\bridge\currently\agent-bridge-host.exe", @"C:\apps\bridge\current", false)]            // a name that only begins the same
    [InlineData(@"C:\data\session-console\1\agent-bridge-host.exe", @"C:\apps\bridge\slots\0.1.2-a", false)]     // elsewhere
    [InlineData(@"C:\build\out\agent-bridge-host.exe", @"C:\build\out", true)]                                   // no installation layout: its own folder
    [InlineData(@"C:\build\other\agent-bridge-host.exe", @"C:\build\out", false)]
    public void A_keepers_program_is_in_the_installation_when_it_is_under_any_payload_an_update_replaces(string image, string hostFolder, bool replaceable) =>
        Assert.Equal(replaceable, KeeperImage.Replaceable(image, hostFolder));
}
