using AgentBridge.Host;
using AgentBridge.Inbox.Launch;
using Xunit;

// #8439: a keeper is never replaced by an update, so it runs the release that started it for ever. On Dec 18 keepers one release behind
// their host were still running hours later, and every turn found never to end was on one of them. The host could not tell: nothing
// said which release a keeper runs.
public sealed partial class HeadlessLauncherTests
{
    const string Ours = "0.1.200", Earlier = "0.1.100";

    // A host that did not start the keepers it serves (it started after them), with its own release and what it reads of each keeper's.
    HeadlessLauncher Later(List<string> lines, Func<KeeperProcess, string?> read, Func<DateTimeOffset>? clock = null, string? release = Ours) =>
        Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, clock, lines.Add, alive: _ => alive, terminate: k => { terminated.Add(k); alive = false; return true; })
        { KeeperCheck = TimeSpan.FromMilliseconds(10), Release = release, ReleaseOf = read });

    bool alive = true;
    readonly List<KeeperProcess> terminated = [];

    // The keeper of a launch an earlier host made registers again with this one, over a new connection.
    async Task<KeeperChannelsTests.Chan> Again(HeadlessLauncher host, Guid key, Guid nonce)
    {
        Assert.Null(await host.Registration()!.RegisterAsync(key, nonce, Keeper));
        var over = new KeeperChannelsTests.Chan();
        host.Registered(key, over);
        return over;
    }

    [Fact]
    public async Task The_host_reads_which_release_each_registered_keeper_runs_and_counts_those_on_another()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var before = Open();
        var (old, unread, same) = (await Connected(before, null), await Connected(before, null), await Connected(before, null));
        var lines = new List<string>();
        string? read = Earlier;
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var host = Later(lines, k => { Assert.Equal(Keeper, k); return read; }, () => now);

        // Before it registers with this host, nothing is known of a keeper.
        Assert.Null(host.KeeperOf(old.Key));
        Assert.Empty(host.OlderKeepers());

        await Again(host, old.Key, old.Nonce);
        Assert.Equal(new KeeperSeen(Keeper.Identity, Earlier, now, now), host.KeeperOf(old.Key));
        Assert.Contains($"[keeper-release] launch {old.Key:D} keeper {Keeper.Pid} runs release {Earlier}; this host runs {Ours}", lines);
        Assert.Contains($"[keeper-release] 1 connected headless keeper(s) run another release than this host's ({Ours})", lines);

        // One whose program cannot be read is unknown, and unknown counts as another release: it is never taken for this host's.
        read = null;
        await Again(host, unread.Key, unread.Nonce);
        Assert.Null(host.KeeperOf(unread.Key)!.Release);
        Assert.Contains($"[keeper-release] launch {unread.Key:D} keeper {Keeper.Pid} runs release unknown; this host runs {Ours}", lines);

        read = Ours;
        await Again(host, same.Key, same.Nonce);
        Assert.Contains($"[keeper-release] launch {same.Key:D} keeper {Keeper.Pid} runs release {Ours}", lines);
        Assert.Equal(new[] { (old.Key, old.Session, (string?)Earlier), (unread.Key, unread.Session, null) }.OrderBy(k => k.Key),
            host.OlderKeepers().Select(k => (k.Request, k.Session, k.Keeper.Release)).OrderBy(k => k.Request));
        Assert.Contains($"[keeper-release] 2 connected headless keeper(s) run another release than this host's ({Ours})", lines);

        // The same process registering again (its link reconnected) is not read again and keeps when it was first seen; only its
        // connection's time moves. One not connected is not counted.
        read = "9.9.9";
        now += TimeSpan.FromMinutes(5);
        var over = await Again(host, old.Key, old.Nonce);
        Assert.Equal(new KeeperSeen(Keeper.Identity, Earlier, now - TimeSpan.FromMinutes(5), now), host.KeeperOf(old.Key));
        over.Closing.SetResult();
        Assert.Equal(unread.Key, Assert.Single(host.OlderKeepers()).Request);
    }

    // A keeper this host started runs this host's release, so nothing is read for it; what is read of another is said in a log line, so
    // only plain version characters of it are kept; and a host that cannot say its own release compares nothing.
    [Fact]
    public async Task A_keeper_this_host_started_runs_its_release_and_a_host_without_one_compares_nothing()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var lines = new List<string>();
        var host = Later(lines, _ => throw new InvalidOperationException("a keeper this host started is not read"));
        var own = await Connected(host, null);
        host.Registered(own.Key, new KeeperChannelsTests.Chan());
        Assert.Equal(Ours, host.KeeperOf(own.Key)!.Release);
        Assert.Empty(host.OlderKeepers());

        var forged = Later(lines, _ => "0.1.7\r\n[keeper-turn] forged");
        await Again(forged, own.Key, own.Nonce);
        Assert.Equal("0.1.7keeper-turnforged", forged.KeeperOf(own.Key)!.Release);

        var unversioned = Later(lines, _ => Earlier, release: null);
        await Again(unversioned, own.Key, own.Nonce);
        Assert.Equal(Earlier, unversioned.KeeperOf(own.Key)!.Release);
        Assert.Empty(unversioned.OlderKeepers());
        Assert.DoesNotContain(lines, l => l.Contains("run another release than this host's ()", StringComparison.Ordinal));
    }

    // The release is the product version of the host library beside the keeper's program, without the build's commit.
    [Fact]
    public void A_release_is_the_librarys_product_version_without_its_commit_and_null_when_it_cannot_be_read()
    {
        var library = typeof(HeadlessLauncher).Assembly.Location;
        var whole = System.Diagnostics.FileVersionInfo.GetVersionInfo(library).ProductVersion!;
        Assert.Equal(whole.Split('+')[0], KeeperImage.Version(library));
        Assert.DoesNotContain('+', KeeperImage.Version(library)!);
        Assert.Null(KeeperImage.Version(Path.Combine(root, "missing", KeeperImage.Library)));
        // A process that is gone (or another that took its pid) has no release.
        Assert.Null(KeeperImage.Release(new KeeperProcess(Environment.ProcessId, DateTimeOffset.UtcNow.AddDays(-400))));
    }
}
