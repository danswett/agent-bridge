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
        var kept = Assert.Single(JsonSerializer.Deserialize<List<UpdateTurn>>(File.ReadAllText(Path.Combine(root, UpdateTurns.FileName)))!);
        Assert.Equal((working.Key, working.Session, "t7"), (kept.Request, kept.Session, kept.Turn));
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
    // session named again; nothing is spawned for it and its turn's receipt is not touched. What the last host kept is said once: which
    // sessions had a turn running, and which keepers are connected again. One that is not is said so, its receipt still its dead keeper's
    // claim: outcome unknown, never processed, never sent again from here.
    [Fact]
    public async Task The_next_host_takes_back_a_keeper_it_did_not_start_and_says_once_which_turns_ran_across_the_update()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var before = Open();
        var back = await Connected(before, "t7");
        var gone = await Connected(before, "t9");
        Assert.NotNull(await before.SuspendForUpdateAsync());
        var started = spawned.Count;

        var lines = new List<string>();
        var said = new List<(UpdateTurn Turn, bool Back)>();
        var after = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, log: lines.Add)
        { KeeperCheck = TimeSpan.FromMilliseconds(10), CameBackWithin = TimeSpan.FromMilliseconds(200) });
        after.TurnsAcrossUpdate = said.AddRange;
        Assert.Null(await after.Registration()!.RegisterAsync(back.Key, back.Nonce, Keeper));
        Assert.Null(after.Launch()!.CommitSession(back.Key, Keeper.Identity, back.Session));
        after.Channels.Registered(back.Key, new KeeperChannelsTests.Chan());

        await after.ReportUpdateTurnsAsync(CancellationToken.None);

        Assert.Equal([(back.Session, true), (gone.Session, false)], said.Select(t => (t.Turn.Session, t.Back)).OrderByDescending(t => t.Back));
        Assert.Contains(lines, l => l.Contains($"session {back.Session[..8]} had turn t7 running when the host restarted for the update: its keeper is connected again", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains($"session {gone.Session[..8]} had turn t9 running", StringComparison.Ordinal) && l.Contains("the turn's outcome is unknown", StringComparison.Ordinal));
        Assert.Equal(started, spawned.Count);
        StillTheKeepersClaim(back.Op!.Value);
        StillTheKeepersClaim(gone.Op!.Value);
        Assert.True(Store()!.Launch(gone.Key)!.Registered);

        said.Clear();
        await after.ReportUpdateTurnsAsync(CancellationToken.None);
        Assert.Empty(said);
        Assert.False(File.Exists(Path.Combine(root, UpdateTurns.FileName)));
    }

    // A record that cannot be read is dropped, not said and not left to be tried again; and where a keeper's program is.
    [Fact]
    public void A_record_that_cannot_be_read_says_nothing_and_a_keepers_program_is_placed_by_its_folder()
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, UpdateTurns.FileName), "{ not json");
        Assert.Null(UpdateTurns.Take(root, _ => { }));
        Assert.False(File.Exists(Path.Combine(root, UpdateTurns.FileName)));

        Assert.True(KeeperImage.Under(@"C:\apps\bridge\current\agent-bridge-host.exe", @"C:\apps\bridge\current\"));
        Assert.False(KeeperImage.Under(@"C:\data\session-console\1\agent-bridge-host.exe", @"C:\apps\bridge\current"));
        Assert.False(KeeperImage.Under(@"C:\apps\bridge\current-other\agent-bridge-host.exe", @"C:\apps\bridge\current"));
    }
}
