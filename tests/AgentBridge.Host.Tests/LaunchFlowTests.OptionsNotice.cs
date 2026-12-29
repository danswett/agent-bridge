using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #7698 S2: launch.options carries a version that moves when what it answers moves, and a channel whose hello offered launch is
// told launch.options.changed, gathered over NoticeDelay. Notice itself is not advertised until every input is evented (S2b).
public sealed partial class LaunchFlowTests
{
    static readonly TimeSpan NoticeDelay = TimeSpan.FromSeconds(2);

    static List<int> Notices(LaunchService service)
    {
        var told = new List<int>();
        service.OptionsChanged += v => { lock (told) { told.Add(v); } };
        return told;
    }

    [Fact]
    public async Task An_unchanged_ask_keeps_the_options_version_and_tells_nobody()
    {
        var (service, time, _) = await BudgetedAsync(hold: false);
        var told = Notices(service);

        Assert.Equal(1, (await service.OptionsResolvedAsync()).Options.Version);
        Assert.Equal(1, (await service.OptionsResolvedAsync()).Options.Version);
        time.Advance(NoticeDelay);

        Assert.Empty(told);
    }

    // Not evented into the version: the ask's own compare finds the new session. The store caches its list until its
    // folder watcher reports the write, which can land after the next ask (#10120), so ask until it has.
    [Fact]
    public async Task A_new_resumable_session_found_at_an_ask_moves_the_version_and_tells_once()
    {
        var (service, time, _) = await BudgetedAsync(hold: false);
        var told = Notices(service);
        Assert.Equal(1, (await service.OptionsResolvedAsync()).Options.Version);

        Resumable("44444444-4444-4444-8444-444444444444", app, "Newer still", DateTimeOffset.UtcNow);
        var moved = await service.OptionsResolvedAsync();
        for (var until = DateTime.UtcNow.AddSeconds(10); moved.Options.Version == 1 && DateTime.UtcNow < until;)
        {
            await Task.Delay(20);
            moved = await service.OptionsResolvedAsync();
        }
        Assert.Equal(2, moved.Options.Version);
        Assert.Contains("44444444-4444-4444-8444-444444444444", moved.Options.Resumable.Select(r => r.Id));
        Assert.Equal(2, (await service.OptionsResolvedAsync()).Options.Version);
        Assert.Empty(told);
        time.Advance(NoticeDelay);

        Assert.Equal([2], told);
    }

    [Fact]
    public async Task Remote_folder_trust_and_trusted_devices_move_the_version_only_when_they_change_with_one_notice_for_both()
    {
        var (service, time, _) = await BudgetedAsync(hold: false);
        var told = Notices(service);
        service.RemoteFolderTrust = service.RemoteFolderTrust;
        service.TrustDevices = [.. service.TrustDevices];
        time.Advance(NoticeDelay);
        Assert.Empty(told);

        service.RemoteFolderTrust = !service.RemoteFolderTrust;
        service.TrustDevices = [.. service.TrustDevices, "device-1"];
        time.Advance(NoticeDelay);

        Assert.Equal([3], told);
        Assert.Equal(3, (await service.OptionsResolvedAsync()).Options.Version);
    }

    [Fact]
    public async Task A_session_starting_moves_the_version_before_anyone_asks()
    {
        var (service, time, _) = await BudgetedAsync(hold: false);
        var told = Notices(service);

        Live("55555555-5555-4555-8555-555555555555", 901);
        // The source tells its change on its own thread; nudge until it has.
        for (var i = 0; i < 200 && told.Count == 0; i++) { time.Advance(NoticeDelay); await Task.Delay(10); }

        Assert.Equal([2], told);
    }

    // #7697 H1: a resumable store's change is told while anyone watches, with no ask; the store's watcher reports on its own thread.
    [Fact]
    public async Task An_ended_sessions_store_change_tells_the_watchers_before_anyone_asks()
    {
        var (service, time, _) = await BudgetedAsync(hold: false);
        service.Watched(1);
        var told = Notices(service);
        Assert.Equal(1, (await service.OptionsResolvedAsync()).Options.Version);

        Resumable("44444444-4444-4444-8444-444444444444", app, "Newer still", DateTimeOffset.UtcNow);

        Assert.Equal([2], await ToldAsync(told, time, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), service));
    }

    // A live session writes its transcript every few seconds; its end is what moves the list, and Moved tells that.
    [Fact]
    public async Task A_live_sessions_transcript_write_tells_nobody()
    {
        const string Running = "66666666-6666-4666-8666-666666666666";
        Live(Running, 902);
        var (service, time, _) = await BudgetedAsync(hold: false);
        service.Watched(1);
        var told = Notices(service);
        Assert.Equal(1, (await service.OptionsResolvedAsync()).Options.Version);
        var scans = service.Resumable.Scans("copilot");

        File.AppendAllText(Path.Combine(f.CopilotHome, "session-state", Running, "events.jsonl"), "{}\n");
        // Seen once the store reads its list again.
        for (var until = DateTime.UtcNow.AddSeconds(10); service.Resumable.Scans("copilot") == scans && DateTime.UtcNow < until;)
        {
            await Task.Delay(20);
            await service.OptionsResolvedAsync();
        }
        Assert.NotEqual(scans, service.Resumable.Scans("copilot"));
        // The write armed no recheck: a live transcript changes nothing offered, so a recheck would read in full for nothing.
        Assert.False(service.ConfigSettling);
        time.Advance(NoticeDelay);

        Assert.Empty(told);
    }

    [Fact]
    public async Task A_discovery_hold_and_its_end_each_tell_the_watchers()
    {
        Resumable(Newest, app, "Newest", DateTimeOffset.UtcNow.AddHours(-1));
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var holding = new HoldingSource(source);
        var service = Launcher(Config(), discovery: holding, time: time);
        service.Watched(1);
        await service.RecheckAsync();
        var told = Notices(service);

        holding.Hold(new DiscoveryHeld("not complete", [AgentKind.Copilot]));
        Assert.Equal([2], await ToldAsync(told, time, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), service));
        lock (told) { told.Clear(); }
        holding.Hold(null);

        Assert.Equal([3], await ToldAsync(told, time, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), service));
    }

    sealed class HoldingSource(ISessionSource inner) : ISessionSource
    {
        public long Revision => inner.Revision;
        public event EventHandler<SessionChange>? Changed { add => inner.Changed += value; remove => inner.Changed -= value; }
        public event Action? HeldChanged;
        public IReadOnlyList<Session> Snapshot() => inner.Snapshot();
        public SessionList List(string? cursor = null) => inner.List(cursor);
        public Session? Get(string id) => inner.Get(id);
        public SessionSubscription Subscribe() => inner.Subscribe();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => inner.RefreshAsync(cancellationToken);
        public Task StartAsync(CancellationToken cancellationToken = default) => inner.StartAsync(cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public DiscoveryHeld? Held { get; private set; }
        public void Hold(DiscoveryHeld? held) { Held = held; HeldChanged?.Invoke(); }
    }

    [Fact]
    public async Task A_channel_whose_hello_offered_launch_and_its_notice_is_told_the_options_changed()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var launcher = Launcher(Config(), time: time);
        host.Hub.Handler = new SessionService(source, new MachineInfo("host-id", machineName, "windows", "0.1.0"), launcher: launcher).HandleAsync;
        var ch = await OpenAsync();
        var hello = await RequestAsync(ch, Ops.Hello, new { changes = true });
        var offered = hello.GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()).ToList();
        Assert.Contains(LaunchProtocol.Capability, offered);
        // #10056 review: not announced while a resumable store's change or a non-evented input tells no client.
        Assert.DoesNotContain(LaunchProtocol.Notice, offered);

        launcher.RemoteFolderTrust = !launcher.RemoteFolderTrust;
        time.Advance(NoticeDelay);

        var told = await ch.Events.ReadAsync().AsTask().WaitAsync(Patience);
        Assert.Equal(LaunchProtocol.OptionsChanged, told.Name);
        Assert.Equal(2, told.Data.GetProperty("version").GetInt32());
    }
}
