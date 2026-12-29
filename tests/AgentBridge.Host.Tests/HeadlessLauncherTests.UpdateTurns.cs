using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Host;
using Xunit;

// Owner, Dec 18: a machine whose headless sessions were always in a turn could not update all day: the host's stop was always refused.
public sealed partial class HeadlessLauncherTests
{
    // A named session whose keeper is connected; with a turn: an operation claimed for dispatch, and the keeper's report of it.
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

    // #9043, unattended (Chief, Dec 15; #9049): a turn refuses the stop, all or none; nothing is suspended or ended, the receipt untouched.
    [Fact]
    public async Task An_unattended_update_refuses_while_a_session_is_in_a_turn_and_touches_no_keeper()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var lines = new List<string>();
        var headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, log: lines.Add) { KeeperCheck = TimeSpan.FromMilliseconds(10) });
        headless.InPackage = _ => true;
        var working = await Connected(headless, "t7");
        var idle = await Connected(headless, null);

        var busy = await Assert.ThrowsAsync<TurnsBusyException>(() => headless.SuspendForUpdateAsync());

        Assert.Equal(1, busy.Busy);
        Assert.Empty(working.Channel.Sent);
        Assert.Empty(idle.Channel.Sent);
        Assert.Equal((true, true), (Store()!.Launch(working.Key)!.Registered, Store()!.Launch(idle.Key)!.Registered));
        Assert.Empty(headless.Suspended());
        StillTheKeepersClaim(working.Op!.Value);
        Assert.Contains(lines, l => l.StartsWith("not stopping for the update yet: headless session", StringComparison.Ordinal));
    }

    // Q2, #9043: an unattended bounded wait (AutoTurnWait) still refuses past its bound: TurnsBusyException, none ended; the idle hold is kept
    // for the retry (CarryHolds, #8864), which adopts it.
    [Fact]
    public async Task An_unattended_bounded_wait_refuses_past_its_bound_and_keeps_its_holds_for_the_retry()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        headless.InPackage = _ => true;
        var working = await Connected(headless, "t7");
        var idle = await Connected(headless, null);

        var busy = await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero));

        Assert.Equal(1, busy.Busy);
        Assert.Empty(working.Channel.Sent);
        Assert.Empty(idle.Channel.Sent);
        Assert.Equal((true, true), (Store()!.Launch(working.Key)!.Registered, Store()!.Launch(idle.Key)!.Suspended));
        Assert.Empty(headless.Suspended());
        Assert.NotNull(await headless.SuspendForUpdateAsync(await headless.HoldTurnsAsync(TimeSpan.Zero, overTurns: true)));
        StillTheKeepersClaim(working.Op!.Value);
    }

    // #10374: mail queued for a session and not yet read.
    Guid Mail(string session)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("are you there?");
        var op = Guid.NewGuid();
        Assert.NotNull(Store()!.Admit(Envelope.Create(new(1, op, "acct", new(session, AddressMode.SuccessorAllowed, null), Guid.NewGuid(), 1, 1, Verb.Append,
            MessageClass.Normal, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)),
            bytes, DateTimeOffset.UtcNow, null, "c", null, null), new(OriginKind.Person, "local", null))).Receipt);
        return op;
    }
    void Read(Guid op) => Assert.Null(Store()!.Transition(op, Store()!.Outcome(op)!.Value.Revision, new Receipt(ReceiptState.Queued).Move(ReceiptState.Processed)));

    // #10374 (B, Eng R8): P0, sessions held deaf for hours while one other stayed in a turn: an unattended update's retries kept adopting
    // the same holds. One held MaxHeld is given back to read its mail, and no retry holds it again until that mail is read.
    [Fact]
    public async Task A_keeper_held_MaxHeld_is_given_back_and_not_held_again_until_its_mail_is_read()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var now = DateTimeOffset.UtcNow;
        var headless = Open(clock: () => now);
        headless.InPackage = _ => true;
        var working = await Connected(headless, "t7");
        var idle = await Connected(headless, null);
        await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero));
        var mail = Mail(idle.Session);
        now += HeadlessLauncher.MaxHeld - TimeSpan.FromSeconds(1);
        await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero));
        Assert.True(Store()!.Launch(idle.Key)!.Suspended);

        now += TimeSpan.FromSeconds(1);
        Assert.Equal(2, (await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero))).Busy);
        Assert.True(Store()!.Launch(idle.Key)!.Registered);
        Assert.Equal(2, (await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero))).Busy);
        Assert.True(Store()!.Launch(idle.Key)!.Registered);

        Read(mail);
        Assert.Equal(1, (await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero))).Busy);
        Assert.True(Store()!.Launch(idle.Key)!.Suspended);
        StillTheKeepersClaim(working.Op!.Value);
    }

    // #10374 review: mail the dispatcher parks for good stays queued; the keeper it was given back for counts as reading only MaxHeld, so it
    // does not refuse every later unattended update.
    [Fact]
    public async Task A_keeper_given_back_stops_counting_as_reading_MaxHeld_later_even_if_its_mail_stays_queued()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var now = DateTimeOffset.UtcNow;
        var headless = Open(clock: () => now);
        headless.InPackage = _ => true;
        var working = await Connected(headless, "t7");
        var idle = await Connected(headless, null);
        await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero));
        Mail(idle.Session);
        now += HeadlessLauncher.MaxHeld;
        Assert.Equal(2, (await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero))).Busy);

        now += HeadlessLauncher.MaxHeld;
        Assert.Equal(1, (await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero))).Busy);
        Assert.True(Store()!.Launch(idle.Key)!.Suspended);
        StillTheKeepersClaim(working.Op!.Value);
    }

    // #10374 (A, Eng R8): a person's message to a session held between an unattended update's tries gives the hold back at once; the
    // next try does not hold it again while that message is unread. A session no update holds is left alone.
    [Fact]
    public async Task A_persons_message_wakes_a_session_held_between_an_updates_tries()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        headless.InPackage = _ => true;
        var working = await Connected(headless, "t7");
        var idle = await Connected(headless, null);
        headless.Wake(idle.Session);
        await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero));
        Assert.True(Store()!.Launch(idle.Key)!.Suspended);

        var mail = Mail(idle.Session);
        headless.Wake(idle.Session);
        Assert.True(Store()!.Launch(idle.Key)!.Registered);
        Assert.Equal(2, (await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero))).Busy);
        Assert.True(Store()!.Launch(idle.Key)!.Registered);
        Read(mail);
        await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero));
        Assert.True(Store()!.Launch(idle.Key)!.Suspended);
        StillTheKeepersClaim(working.Op!.Value);
    }

    // A person's press (owner, Dec 18) never refuses for a turn: past its bound a keeper in a turn outside the installation is left running;
    // one inside it or unreadable is suspended and asked to end over its turn for the new host to resume. 7HWbt-/7HhjY8: so is an idle one; an
    // idle one outside it is given back, still registered, and never asked to end. 7HWbua: a press goes on when a suspended keeper's link
    // broke before it could be asked to end; it stays suspended, its keeper exits on its own, and the new host resumes it.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task A_persons_update_goes_on_past_its_bound_and_suspends_only_a_keeper_in_a_turn_inside_the_installation(bool inside, bool reached)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        headless.InPackage = _ => inside;
        var working = await Connected(headless, "t7");
        var idle = await Connected(headless, null);
        if (!reached) { headless.Channels.Registered(working.Key, new KeeperChannelsTests.Chan { Fails = new IOException("pipe broken") }); }

        var held = await headless.HoldTurnsAsync(TimeSpan.Zero, overTurns: true);
        var suspension = await headless.SuspendForUpdateAsync(held);

        Assert.NotNull(suspension);
        Assert.True(suspension.Complete);
        Assert.Equal(inside ? [Keeper, Keeper] : [], suspension.Ended);
        Assert.Equal(inside ? ["keeper.end"] : Array.Empty<string>(), idle.Channel.Sent);
        Assert.Equal(inside && reached ? ["keeper.end"] : Array.Empty<string>(), working.Channel.Sent);
        Assert.Equal((inside, !inside), (Store()!.Launch(working.Key)!.Suspended, Store()!.Launch(working.Key)!.Registered));
        Assert.Equal((inside, !inside), (Store()!.Launch(idle.Key)!.Suspended, Store()!.Launch(idle.Key)!.Registered));
        StillTheKeepersClaim(working.Op!.Value);
    }

    // Eng, #9043: the keeper a person's press stops over its turn (it runs from the installation) is resumed by the new host after the restart.
    // Q2: so is one whose link is gone but whose keeper runs (the install ends it too), not asked to end; one exited (ended) is never resumed.
    [Theory, InlineData(true), InlineData(false)]
    public async Task A_keeper_a_persons_update_stopped_over_its_turn_is_resumed_by_the_next_host(bool goneRuns)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var old = Open(alive: _ => goneRuns);
        old.InPackage = _ => true;
        var (working, gone) = (await Connected(old, "t7"), await Connected(old, null));
        gone.Channel.Closing.SetResult();
        Assert.True((await old.SuspendForUpdateAsync(await old.HoldTurnsAsync(TimeSpan.Zero, overTurns: true)))!.Complete);
        Assert.Equal(["keeper.end"], working.Channel.Sent);
        Assert.Empty(gone.Channel.Sent);
        var next = Open();
        Assert.Equal((goneRuns ? new[] { working.Key, gone.Key } : [working.Key]).Order(), next.Suspended().Select(s => s.Key).Order());
        var kept = next.Suspended().Single(s => s.Key == working.Key);
        Assert.Equal((working.Key, working.Session), (kept.Key, kept.Session));
        var resuming = next.ResumeAsync(Start(working.Key), working.Session, CancellationToken.None);
        var nonce = Guid.Parse(Value(spawned[^1].Arguments, "--nonce"));
        Assert.Contains(working.Session, spawned[^1].Arguments);
        Assert.Null(await next.Registration()!.RegisterAsync(working.Key, nonce, Keeper));
        Assert.Null(next.Launch()!.CommitSession(working.Key, Keeper.Identity, working.Session));
        next.Committed(working.Key, working.Session);
        Assert.Null(await resuming);
        Assert.True(Store()!.Launch(working.Key)!.Registered);
        Assert.Equal(goneRuns ? [gone.Key] : Array.Empty<Guid>(), next.Suspended().Select(s => s.Key));
    }
    // Review of #8396: what an update replaces is every payload of the installation (<root>\current and all of <root>\slots), not the rest
    // of <root>, where the runtime copy may sit. With no such layout, the host's own folder alone.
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
    [InlineData(@"C:\agent-bridge-host.exe", @"C:\", true)]                                                      // a filesystem root
    [InlineData(@"C:\tools\agent-bridge-host.exe", @"C:\", true)]
    public void A_keepers_program_is_in_the_installation_when_it_is_under_any_payload_an_update_replaces(string image, string hostFolder, bool replaceable) =>
        Assert.Equal(replaceable, KeeperImage.Replaceable(Local(image), Local(hostFolder)));

    // Program's top-level code cannot be called from a test, so this pins the order: which keepers are the installation's is known before the
    // host serves, so an update pressed at once never takes every keeper for the installation's and suspends one that runs elsewhere.
    [Fact]
    public void The_host_knows_which_keepers_are_the_installations_before_it_serves()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        var program = System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "Program.cs")),
            @"(?m:^[ \t]*//.*$)", "");
        int Line(string statement) => Assert.Single(System.Text.RegularExpressions.Regex.Matches(program, @"(?m)^[ \t]*" + System.Text.RegularExpressions.Regex.Escape(statement))).Index;
        Assert.True(Line("headless.InPackage = ") < Line("startGate.Serving();"));
    }

    // The cases are written as Windows paths; elsewhere they are the same paths in that platform's form.
    static string Local(string path) => OperatingSystem.IsWindows() ? path : path.Replace("C:", "", StringComparison.Ordinal).Replace('\\', '/');
}
