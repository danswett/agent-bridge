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
    public async Task An_update_leaves_keepers_running_in_a_turn_or_not_and_refuses_nothing()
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
        Assert.Contains("leaving 2 headless keeper(s) running across the update; they register again with the new host", lines);
        Assert.DoesNotContain(lines, l => l.Contains("not stopping", StringComparison.Ordinal));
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
