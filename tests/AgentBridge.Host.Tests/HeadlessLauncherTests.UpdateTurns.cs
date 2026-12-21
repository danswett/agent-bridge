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

    // #9043, by trigger. Unattended (Chief, Dec 15; #9049): while a session is in a turn the stop is refused, all or none, and the updater
    // tries again; nothing is suspended or asked to end, and the turn's receipt is left as it is.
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

        Assert.Null(await headless.SuspendForUpdateAsync());

        Assert.Empty(working.Channel.Sent);
        Assert.Empty(idle.Channel.Sent);
        Assert.Equal((true, true), (Store()!.Launch(working.Key)!.Registered, Store()!.Launch(idle.Key)!.Registered));
        Assert.Empty(headless.Suspended());
        StillTheKeepersClaim(working.Op!.Value);
        Assert.Contains(lines, l => l.StartsWith("not stopping for the update yet: headless session", StringComparison.Ordinal));
    }

    // Q2, #9043: an unattended install's bounded wait (AutoTurnWait) still refuses past its bound, as before: TurnsBusyException, every hold
    // given back, and no keeper asked to end. Only a person's press goes on over a turn.
    [Fact]
    public async Task An_unattended_bounded_wait_refuses_past_its_bound_and_gives_every_hold_back()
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
        Assert.Equal((true, true), (Store()!.Launch(working.Key)!.Registered, Store()!.Launch(idle.Key)!.Registered));
        Assert.Empty(headless.Suspended());
        Assert.NotNull(await headless.SuspendForUpdateAsync(await headless.HoldTurnsAsync(TimeSpan.Zero, overTurns: true)));
        StillTheKeepersClaim(working.Op!.Value);
    }

    // A person's press (owner, Dec 18) never refuses for a turn: past its bound it goes on. A keeper still in a turn outside the installation
    // is left running and registers again with the new host. One that runs from the installation (the runtime copy was not available when
    // it started), which the install would end, or whose program cannot be read, is suspended and asked to end over its turn, so the new host
    // resumes its session; the turn's receipt is left as it is. The idle one is held and suspended either way.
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
        Assert.Equal(reached, suspension.Complete);
        Assert.Equal(inside ? [Keeper, Keeper] : [Keeper], suspension.Ended);
        Assert.Equal(["keeper.end"], idle.Channel.Sent);
        Assert.Equal(inside && reached ? ["keeper.end"] : Array.Empty<string>(), working.Channel.Sent);
        Assert.Equal((inside, !inside), (Store()!.Launch(working.Key)!.Suspended, Store()!.Launch(working.Key)!.Registered));
        Assert.True(Store()!.Launch(idle.Key)!.Suspended);
        StillTheKeepersClaim(working.Op!.Value);
    }

    // Eng, #9043: the keeper a person's press stops over its turn (it runs from the installation) is resumed by the new host after the restart.
    [Fact]
    public async Task A_keeper_a_persons_update_stopped_over_its_turn_is_resumed_by_the_next_host()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var old = Open();
        old.InPackage = _ => true;
        var working = await Connected(old, "t7");
        Assert.True((await old.SuspendForUpdateAsync(await old.HoldTurnsAsync(TimeSpan.Zero, overTurns: true)))!.Complete);
        Assert.Equal(["keeper.end"], working.Channel.Sent);

        var next = Open();
        var kept = Assert.Single(next.Suspended());
        Assert.Equal((working.Key, working.Session), (kept.Key, kept.Session));
        var resuming = next.ResumeAsync(Start(working.Key), working.Session, CancellationToken.None);
        var nonce = Guid.Parse(Value(spawned[^1].Arguments, "--nonce"));
        Assert.Contains(working.Session, spawned[^1].Arguments);
        Assert.Null(await next.Registration()!.RegisterAsync(working.Key, nonce, Keeper));
        Assert.Null(next.Launch()!.CommitSession(working.Key, Keeper.Identity, working.Session));
        next.Committed(working.Key, working.Session);
        Assert.Null(await resuming);
        Assert.True(Store()!.Launch(working.Key)!.Registered);
        Assert.Empty(next.Suspended());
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
    [InlineData(@"C:\agent-bridge-host.exe", @"C:\", true)]                                                      // a filesystem root
    [InlineData(@"C:\tools\agent-bridge-host.exe", @"C:\", true)]
    public void A_keepers_program_is_in_the_installation_when_it_is_under_any_payload_an_update_replaces(string image, string hostFolder, bool replaceable) =>
        Assert.Equal(replaceable, KeeperImage.Replaceable(Local(image), Local(hostFolder)));

    // The cases are written as Windows paths; elsewhere they are the same paths in that platform's form.
    static string Local(string path) => OperatingSystem.IsWindows() ? path : path.Replace("C:", "", StringComparison.Ordinal).Replace('\\', '/');
}
