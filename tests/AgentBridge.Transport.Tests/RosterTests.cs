using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

// The relay's roster of each account's machines (docs/protocol/roster.md): who is listed, who
// may forget, and what is kept across a restart.
public class RosterTests
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    static async Task WhileSamplingAsync(Func<CancellationToken, Task> sample, Func<Task> action)
    {
        using var stop = new CancellationTokenSource();
        var reader = Task.Run(() => sample(stop.Token));
        Exception? failure = null;
        try { await action(); }
        catch (Exception e) { failure = e; throw; }
        finally
        {
            await stop.CancelAsync();
            try { await reader; }
            // A sampler failure must not hide the reconnect or wait failure.
            catch (Exception) when (failure is not null) { }
        }
    }

    static async Task<KnownMachine> UntilKnownAsync(Device d, string id)
    {
        KnownMachine? hit = null;
        await Wait.UntilAsync(() => (hit = d.Relay.Known?.FirstOrDefault(k => k.Id == id)) is not null, $"{id[..8]} listed as offline");
        return hit!;
    }

    static Task UntilGoneAsync(Device d, string id) =>
        Wait.UntilAsync(() => d.Relay.Known is { } k && k.All(m => m.Id != id), $"{id[..8]} not listed");

    static async Task LeaveAsync(TestRelay relay, Device d, Device watcher)
    {
        // Seen first, so seeing it gone is its leaving and not a presence from before it came.
        await watcher.Relay.WaitForPeerAsync(p => p.Id == d.Id, Patience);
        await d.DisposeAsync();
        await Wait.UntilAsync(() => watcher.Relay.Presence.All(p => p.Id != d.Id), "the device left presence");
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_that_says_how_it_starts_is_listed_with_it_and_a_word_the_relay_does_not_know_is_dropped()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        var vm = await relay.ConnectAsync(token, "vm", "host", start: StartModes.Boot);
        var laptop = await relay.ConnectAsync(token, "laptop", "host", start: StartModes.Logon);
        var odd = await relay.ConnectAsync(token, "odd", "host", start: "sleeping");
        var plain = await relay.ConnectAsync(token, "plain", "host");
        var app = await relay.ConnectAsync(token, "app", "app");
        foreach (var h in new[] { vm, laptop, odd, plain }) { await app.Relay.WaitForPeerAsync(p => p.Id == h.Id, Patience); }
        foreach (var h in new[] { vm, laptop, odd, plain }) { await LeaveAsync(relay, h, app); }

        Assert.Equal(StartModes.Boot, (await UntilKnownAsync(app, vm.Id)).Start);
        Assert.Equal(StartModes.Logon, (await UntilKnownAsync(app, laptop.Id)).Start);
        Assert.Null((await UntilKnownAsync(app, odd.Id)).Start);
        var none = await UntilKnownAsync(app, plain.Id);
        Assert.Equal("Offline", none.StatusWords);
        Assert.Equal("Signed out: waiting for sign-in", (await UntilKnownAsync(app, vm.Id)).StatusWords);
        Assert.Equal("Logon only: starts when you sign in", (await UntilKnownAsync(app, laptop.Id)).StatusWords);
    }

    // #9133: only a host that sent caps itself reads them in presence (Eng, #9133): any other reader's frame is as before, with no
    // caps member. The relay keeps only known names and only for a host, and a host that said nothing lists none.
    [Fact]
    [Trait("Category", "Network")]
    public async Task Only_a_host_that_sent_caps_reads_them_and_every_other_reader_sees_presence_unchanged()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        var able = await relay.ConnectAsync(token, "able", "host", caps: ["bogus", PeerCaps.Receipt, PeerCaps.Receipt]);
        var plain = await relay.ConnectAsync(token, "plain", "host");
        var phone = await relay.ConnectAsync(token, "phone", "app", caps: [PeerCaps.Receipt]);
        var listener = await relay.ConnectAsync(token, "listener", "host", caps: [PeerCaps.Receipt]);
        foreach (var d in new[] { able, plain, phone }) { await listener.Relay.WaitForPeerAsync(p => p.Id == d.Id, Patience); }
        await plain.Relay.WaitForPeerAsync(p => p.Id == able.Id, Patience);

        Assert.Equal([PeerCaps.Receipt], listener.Relay.Presence.Single(p => p.Id == able.Id).Caps);
        Assert.Null(listener.Relay.Presence.Single(p => p.Id == plain.Id).Caps);
        Assert.Null(listener.Relay.Presence.Single(p => p.Id == phone.Id).Caps);
        Assert.False((await RawPresenceAsync(relay, token, "app", able.Id)).TryGetProperty("caps", out _));
        Assert.False((await RawPresenceAsync(relay, token, "host", able.Id)).TryGetProperty("caps", out _));
    }

    // #9133: a relay admits a hello whatever members it does not know, so a host may send caps to a relay from before them.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_hello_with_members_the_relay_does_not_know_is_admitted()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        var able = await relay.ConnectAsync(token, "able", "host", caps: [PeerCaps.Receipt]);
        var entry = await RawPresenceAsync(relay, token, "host", able.Id,
            new() { ["caps"] = new object[] { PeerCaps.Receipt, 7 }, ["zz"] = new { nested = true }, ["future"] = "word" });
        Assert.Equal("""["receipt"]""", entry.GetProperty("caps").GetRawText());
    }

    // A reader speaking its own hello; returns the raw presence entry it is sent for peer.
    static async Task<JsonElement> RawPresenceAsync(TestRelay relay, string token, string kind, string peer, Dictionary<string, object?>? extra = null)
    {
        using var ws = new ClientWebSocket();
        using var key = P256KeyPair.Generate();
        using var cts = new CancellationTokenSource(Patience);
        await ws.ConnectAsync(RelayClient.SocketUri(relay.Url), cts.Token);
        var hello = new Dictionary<string, object?> { ["t"] = "hello", ["token"] = token, ["pub"] = Wire.Hex(key.Public), ["name"] = "raw", ["kind"] = kind };
        foreach (var (k, v) in extra ?? []) { hello[k] = v; }
        await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(hello), WebSocketMessageType.Text, true, cts.Token);
        async Task<JsonElement> NextAsync(string type)
        {
            while (true)
            {
                var frame = await Wire.ReceiveAsync(ws, Wire.MaxFrame, cts.Token) ?? throw new InvalidOperationException("closed");
                if (frame.Type != WebSocketMessageType.Text) { continue; }
                var j = JsonSerializer.Deserialize<JsonElement>(frame.Data);
                if (j.TryGetProperty("t", out var t) && t.GetString() == type) { return j; }
            }
        }
        var c = await NextAsync("challenge");
        var mac = Wire.ProofMac(key.Dh(Wire.Unhex(c.GetProperty("eph").GetString()!)), Wire.Unhex(c.GetProperty("nonce").GetString()!), c.GetProperty("account").GetString()!);
        await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { t = "proof", mac = Wire.Hex(mac) }), WebSocketMessageType.Text, true, cts.Token);
        // The relay announces a device before its ready, so presence is read from here on.
        while (true)
        {
            var presence = await NextAsync("presence");
            if (presence.TryGetProperty("devices", out var devices)
                && devices.EnumerateArray().FirstOrDefault(d => d.GetProperty("id").GetString() == peer) is { ValueKind: JsonValueKind.Object } hit)
            { return hit.Clone(); }
        }
    }

    [Theory]
    [InlineData("""["receipt"]""", true)]
    [InlineData("""[1, null, "RECEIPT", "receipt"]""", true)]
    [InlineData("""["a","b","c","d","e","f","g","h","receipt"]""", false)]
    [InlineData("""["other"]""", false)]
    [InlineData("\"receipt\"", false)]
    [InlineData("null", false)]
    public void Only_a_known_name_in_the_first_eight_is_kept(string json, bool kept)
    {
        var caps = PeerCaps.Clean(JsonDocument.Parse(json).RootElement);
        if (kept) { Assert.Equal([PeerCaps.Receipt], caps); } else { Assert.Null(caps); }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_that_has_left_is_listed_as_offline_with_when_it_was_last_seen_and_one_online_is_not()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        var host = await relay.ConnectAsync(token, "laptop", "host");
        var app = await relay.ConnectAsync(token, "app", "app");
        await app.Relay.WaitForPeerAsync(p => p.Id == host.Id, Patience);
        Assert.NotNull(app.Relay.Known);
        Assert.DoesNotContain(app.Relay.Known!, k => k.Id == host.Id);

        var before = DateTimeOffset.UtcNow;
        await LeaveAsync(relay, host, app);
        var known = await UntilKnownAsync(app, host.Id);

        Assert.Equal(("laptop", "host"), (known.Name, known.Kind));
        Assert.InRange(known.LastSeen, before.AddSeconds(-1), DateTimeOffset.UtcNow.AddSeconds(1));
    }

    // HA retirement row 2 (machine presence), HA off (#1396): a machine appears in presence when it starts and drops to the offline list when it
    // stops, every time, with no Home Assistant anywhere. Repeated three times; the whole sequence stays well inside the minute the row allows.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_machine_that_stops_and_starts_three_times_is_offline_after_each_stop_and_online_after_each_start_within_a_minute()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        var app = await relay.ConnectAsync(token, "app", "app");
        var host = await relay.ConnectAsync(token, "desk", "host");
        var (id, key) = (host.Id, host.Key);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var cycle = 1; cycle <= 3; cycle++)
        {
            await app.Relay.WaitForPeerAsync(p => p.Id == id, Patience);
            Assert.DoesNotContain(app.Relay.Known!, k => k.Id == id);
            var stoppedAt = DateTimeOffset.UtcNow;
            await LeaveAsync(relay, host, app);
            var known = await UntilKnownAsync(app, id);
            Assert.InRange(known.LastSeen, stoppedAt.AddSeconds(-1), DateTimeOffset.UtcNow.AddSeconds(1));
            Assert.DoesNotContain(app.Relay.Presence, p => p.Id == id);
            host = await relay.ConnectAsync(token, "desk", "host", key);
        }
        await app.Relay.WaitForPeerAsync(p => p.Id == id, Patience);
        Assert.DoesNotContain(app.Relay.Known!, k => k.Id == id);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), $"three stop/start cycles took {clock.Elapsed}");
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Only_hosts_are_recorded_and_each_only_as_itself()
    {
        var store = new MemoryRosterStore();
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        await using var relay = await TestRelay.StartAsync(o => { o.TokenKey = key; o.Roster.Store = store; });
        var token = relay.TokenFor(1, "octo");
        var app = await relay.ConnectAsync(token, "app", "app");
        var pwa = await relay.ConnectAsync(token, "phone", "pwa");
        var test = await relay.ConnectAsync(token, "test", "test");
        var host = await relay.ConnectAsync(token, "desk", "host");
        await LeaveAsync(relay, pwa, app);
        await LeaveAsync(relay, test, app);
        await LeaveAsync(relay, host, app);

        await UntilKnownAsync(app, host.Id);

        // The roster holds the id the host proved and the name it gave; the others left no trace,
        // in presence or in storage.
        Assert.Equal([(host.Id, "desk")], app.Relay.Known!.Select(k => (k.Id, k.Name)));
        var roster = relay.App.Services.GetRequiredService<MachineRoster>();
        await roster.FlushAsync(all: true);
        Assert.Equal([(host.Id, "desk", "host")], Read(store, roster, "1").Machines.Select(m => (m.Id, m.Name, m.Kind)));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Another_accounts_machines_are_never_listed_and_cannot_be_forgotten()
    {
        await using var relay = await TestRelay.StartAsync();
        var mine = relay.TokenFor(1, "octo");
        var theirs = relay.TokenFor(2, "mallory");
        var app = await relay.ConnectAsync(mine, "app", "app");
        var host = await relay.ConnectAsync(mine, "desk", "host");
        var mallory = await relay.ConnectAsync(theirs, "mallory", "app");
        await LeaveAsync(relay, host, app);
        await UntilKnownAsync(app, host.Id);

        var refused = await mallory.Relay.ForgetAsync(host.Id);

        Assert.Equal("not-found", refused);
        Assert.Empty(mallory.Relay.Known!);
        Assert.Contains(app.Relay.Known!, k => k.Id == host.Id);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Only_a_persons_device_can_forget_a_machine()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        var app = await relay.ConnectAsync(token, "app", "app");
        var otherHost = await relay.ConnectAsync(token, "server", "host");
        var test = await relay.ConnectAsync(token, "test", "test");
        var gone = await relay.ConnectAsync(token, "desk", "host");
        await LeaveAsync(relay, gone, app);
        await UntilKnownAsync(app, gone.Id);

        // A host is where an agent acts; it never forgets a machine, and neither does a test device.
        Assert.Equal("not-allowed", await otherHost.Relay.ForgetAsync(gone.Id));
        Assert.Equal("not-allowed", await test.Relay.ForgetAsync(gone.Id));
        Assert.Contains(app.Relay.Known!, k => k.Id == gone.Id);

        foreach (var kind in new[] { "app", "pwa", "phone" })
        {
            var person = await relay.ConnectAsync(token, kind, kind);
            var again = await relay.ConnectAsync(token, "desk", "host", gone.Key);
            await LeaveAsync(relay, again, app);
            await UntilKnownAsync(person, gone.Id);
            Assert.Null(await person.Relay.ForgetAsync(gone.Id));
            // Every device of the account hears at once.
            await UntilGoneAsync(app, gone.Id);
            await UntilGoneAsync(otherHost, gone.Id);
        }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_coming_back_online_is_in_presence_or_the_offline_list_of_every_snapshot_never_neither()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        var app = await relay.ConnectAsync(token, "app", "app");
        var gone = await relay.ConnectAsync(token, "desk", "host");
        await LeaveAsync(relay, gone, app);
        await UntilKnownAsync(app, gone.Id);
        var before = app.Relay.Snapshot;

        // Read as a usage poll reads it, over and over while the host comes back (#206): each
        // snapshot's two lists are one presence message's, so the host is never in neither.
        var neither = 0;
        var samples = 0;
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var online = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await WhileSamplingAsync(async stop =>
        {
            while (!stop.IsCancellationRequested)
            {
                var snap = app.Relay.Snapshot;
                if (snap.Presence.Any(p => p.Id == gone.Id)) { online.TrySetResult(); }
                else if (snap.Known?.Any(k => k.Id == gone.Id) != true) { neither++; }
                samples++;
                reading.TrySetResult();
                await Task.Yield();
            }
        }, async () =>
        {
            await reading.Task.WaitAsync(Patience);
            await using var again = await relay.ConnectAsync(token, "desk", "host", gone.Key);
            await app.Relay.WaitForPeerAsync(p => p.Id == gone.Id, Patience);
            await online.Task.WaitAsync(Patience);
            var now = app.Relay.Snapshot;
            Assert.Contains(now.Presence, p => p.Id == gone.Id);
            Assert.DoesNotContain(now.Known!, k => k.Id == gone.Id);
        });

        Assert.True(samples > 0);
        Assert.Equal(0, neither);
        Assert.DoesNotContain(before.Presence, p => p.Id == gone.Id);
        Assert.Contains(before.Known!, k => k.Id == gone.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_reconnect_cancels_and_awaits_the_sampler_without_hiding_its_failure(bool samplerFails)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new IOException("reconnect failed");
        var operation = WhileSamplingAsync(async stop =>
        {
            using var registration = stop.Register(() => cancelled.TrySetResult());
            started.TrySetResult();
            await finish.Task;
            if (samplerFails) { throw new InvalidOperationException("sampler failed"); }
        }, async () =>
        {
            await started.Task.WaitAsync(Patience);
            throw failure;
        });

        try
        {
            await cancelled.Task.WaitAsync(Patience);
            Assert.False(operation.IsCompleted);
        }
        finally
        {
            finish.TrySetResult();
            try { await operation; }
            catch (Exception) { }
        }
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => operation));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_online_machine_an_unknown_one_and_a_malformed_id_are_refused()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        var app = await relay.ConnectAsync(token, "app", "app");
        var host = await relay.ConnectAsync(token, "desk", "host");
        await app.Relay.WaitForPeerAsync(p => p.Id == host.Id, Patience);

        Assert.Equal("online", await app.Relay.ForgetAsync(host.Id));
        Assert.Equal("online", await app.Relay.ForgetAsync(host.Id.ToUpperInvariant()));
        Assert.Equal("not-found", await app.Relay.ForgetAsync(Convert.ToHexString(RandomNumberGenerator.GetBytes(Wire.IdBytes)).ToLowerInvariant()));
        Assert.Equal("bad-request", await app.Relay.ForgetAsync("not a device"));
        Assert.Equal("bad-request", await app.Relay.ForgetAsync(""));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_forgotten_machine_that_comes_back_is_listed_again_when_it_next_leaves()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        var app = await relay.ConnectAsync(token, "app", "app");
        var host = await relay.ConnectAsync(token, "desk", "host");
        await LeaveAsync(relay, host, app);
        await UntilKnownAsync(app, host.Id);
        Assert.Null(await app.Relay.ForgetAsync(host.Id));
        await UntilGoneAsync(app, host.Id);

        var back = await relay.ConnectAsync(token, "desk", "host", host.Key);
        await app.Relay.WaitForPeerAsync(p => p.Id == host.Id, Patience);
        await LeaveAsync(relay, back, app);

        await UntilKnownAsync(app, host.Id);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Forgets_are_rate_limited_per_account()
    {
        await using var relay = await TestRelay.StartAsync(o => o.Roster.MaxForgetsPerMinute = 2);
        var token = relay.TokenFor(1, "octo");
        var app = await relay.ConnectAsync(token, "app", "app");
        var nobody = Convert.ToHexString(RandomNumberGenerator.GetBytes(Wire.IdBytes)).ToLowerInvariant();

        Assert.Equal("not-found", await app.Relay.ForgetAsync(nobody));
        Assert.Equal("not-found", await app.Relay.ForgetAsync(nobody));
        Assert.Equal("rate-limited", await app.Relay.ForgetAsync(nobody));
        // A second device of the same account shares the limit.
        var phone = await relay.ConnectAsync(token, "phone", "pwa");
        Assert.Equal("rate-limited", await phone.Relay.ForgetAsync(nobody));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task The_oldest_offline_machines_go_past_the_cap()
    {
        await using var relay = await TestRelay.StartAsync(o => o.Roster.MaxMachines = 3);
        var token = relay.TokenFor(1, "octo");
        var app = await relay.ConnectAsync(token, "app", "app");
        var ids = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            var host = await relay.ConnectAsync(token, $"host {i}", "host");
            ids.Add(host.Id);
            await LeaveAsync(relay, host, app);
            await UntilKnownAsync(app, host.Id);
            await Task.Delay(20);
        }

        Assert.Equal(ids[2..].AsEnumerable().Reverse(), app.Relay.Known!.Select(k => k.Id));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_relay_without_a_roster_says_nothing_of_one_and_a_client_does_not_ask()
    {
        await using var relay = await TestRelay.StartAsync(o => o.Roster.Backend = "off");
        var token = relay.TokenFor(1, "octo");
        var app = await relay.ConnectAsync(token, "app", "app");
        var host = await relay.ConnectAsync(token, "desk", "host");
        await LeaveAsync(relay, host, app);

        Assert.Null(app.Relay.Known);
        Assert.Equal("unsupported", await app.Relay.ForgetAsync(host.Id));
    }

    static string Renewed(TestRelay relay, long id, string login) =>
        relay.App.Services.GetRequiredService<Tokens>().Issue(new Account(id.ToString(), login), renewed: true).Token;

    // Eng m201 (token renewal's residual): a machine new to the account whose first connection came with a renewed token, or one near
    // its end, is marked in the machine list, online and offline; one the account already had is not, whatever token it uses later.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_new_machine_whose_first_token_was_renewed_or_nearly_ended_is_marked_and_a_known_one_is_not()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        var app = await relay.ConnectAsync(token, "app", "app");
        using var homeKey = P256KeyPair.Generate();
        await LeaveAsync(relay, await relay.ConnectAsync(token, "home", "host", homeKey), app);
        var home = await relay.ConnectAsync(Renewed(relay, 1, "octo"), "home", "host", homeKey);
        var copied = await relay.ConnectAsync(Renewed(relay, 1, "octo"), "elsewhere", "host");

        Assert.Null((await app.Relay.WaitForPeerAsync(p => p.Id == home.Id, Patience)).FirstToken);
        Assert.Equal(FirstTokens.Renewed, (await app.Relay.WaitForPeerAsync(p => p.Id == copied.Id, Patience)).FirstToken);
        await LeaveAsync(relay, copied, app);
        Assert.Equal(FirstTokens.Renewed, (await UntilKnownAsync(app, copied.Id)).FirstToken);

        await using var shortLived = await TestRelay.StartAsync(o => o.TokenLifetime = TimeSpan.FromDays(5));
        var watcher = await shortLived.ConnectAsync(shortLived.TokenFor(2, "dana"), "app", "app");
        var late = await shortLived.ConnectAsync(shortLived.TokenFor(2, "dana"), "late", "host");
        Assert.Equal(FirstTokens.NearExpiry, (await watcher.Relay.WaitForPeerAsync(p => p.Id == late.Id, Patience)).FirstToken);
    }

    // A relay that has not yet read the account's stored roster cannot tell a new machine from a known one: the stored copy decides,
    // so a machine it has is never marked by a reconnect, and a mark it has survives a restart.
    [Fact]
    [Trait("Category", "Network")]
    public async Task After_a_restart_the_stored_roster_decides_which_machines_are_marked()
    {
        var store = new MemoryRosterStore();
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var homeKey = P256KeyPair.Generate();
        string copiedId;
        await using (var relay = await TestRelay.StartAsync(o => { o.TokenKey = key; o.Roster.Store = store; }))
        {
            var app = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "app", "app");
            await LeaveAsync(relay, await relay.ConnectAsync(relay.TokenFor(1, "octo"), "home", "host", homeKey), app);
            var copied = await relay.ConnectAsync(Renewed(relay, 1, "octo"), "elsewhere", "host");
            copiedId = copied.Id;
            await LeaveAsync(relay, copied, app);
            await UntilKnownAsync(app, copiedId);
            await relay.App.StopAsync();
        }

        await using var again = await TestRelay.StartAsync(o => { o.TokenKey = key; o.Roster.Store = store; });
        var home = await again.ConnectAsync(Renewed(again, 1, "octo"), "home", "host", homeKey);
        var phone = await again.ConnectAsync(again.TokenFor(1, "octo"), "phone", "pwa");
        Assert.Equal(FirstTokens.Renewed, (await UntilKnownAsync(phone, copiedId)).FirstToken);
        await Wait.UntilAsync(() => phone.Relay.Presence.Any(p => p.Id == home.Id), "home online");
        Assert.Null(phone.Relay.Presence.Single(p => p.Id == home.Id).FirstToken);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_restarted_relay_still_knows_the_accounts_machines_from_its_store()
    {
        var store = new MemoryRosterStore();
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        string hostId;
        await using (var relay = await TestRelay.StartAsync(o => { o.TokenKey = key; o.Roster.Store = store; o.Roster.FlushEvery = TimeSpan.FromHours(1); }))
        {
            var token = relay.TokenFor(1, "octo");
            var app = await relay.ConnectAsync(token, "app", "app");
            var host = await relay.ConnectAsync(token, "desk", "host");
            hostId = host.Id;
            await LeaveAsync(relay, host, app);
            await UntilKnownAsync(app, host.Id);
            // Written as the app stops, not by the periodic writer, whose interval is far off.
            Assert.Equal(0, store.Count);
            await relay.App.StopAsync();
        }
        // Stored under an opaque name, never the account id: an HMAC under a key from the token key.
        Assert.Equal([Replica(store, key).Roster.NameOf("1")], store.Names);
        Assert.Matches("^v1/[0-9a-f]{64}\\.json$", store.Names.Single());

        await using var again = await TestRelay.StartAsync(o => { o.TokenKey = key; o.Roster.Store = store; });
        var phone = await again.ConnectAsync(again.TokenFor(1, "octo"), "phone", "pwa");
        var known = await UntilKnownAsync(phone, hostId);
        Assert.Equal("desk", known.Name);
        // Another account sees none of it.
        var mallory = await again.ConnectAsync(again.TokenFor(2, "mallory"), "mallory", "pwa");
        Assert.Empty(mallory.Relay.Known!);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_receives_confirmation_when_its_first_complete_roster_was_delayed()
    {
        var store = new FlakyStore { Down = true };
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var relay = await TestRelay.StartAsync(o =>
        {
            o.TokenKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            o.Roster.Store = store;
            o.Roster.Time = time;
            o.Roster.StoreTimeout = TimeSpan.FromMilliseconds(100);
        });
        var host = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "Desk", "host");
        Assert.Null(host.Relay.Snapshot.Known);

        store.Down = false;
        await relay.App.Services.GetRequiredService<MachineRoster>().FlushAsync();

        await Wait.UntilAsync(() => host.Relay.Snapshot is { Known: not null, Previous.Known: not null }, "the first complete roster and its confirmation");
    }

    [Fact]
    public async Task A_stored_roster_needs_the_token_key_so_it_can_be_found_after_a_restart()
    {
        var o = new RelayOptions { Roster = { Store = new ThrowingStore() } };
        var e = Assert.Throws<InvalidOperationException>(() => new MachineRoster(o, Metrics(), NullLogger<MachineRoster>.Instance, o.Roster.Store));
        Assert.Contains("TokenKey", e.Message);
    }

    [Fact]
    public async Task A_stored_roster_that_cannot_be_read_is_logged_once_by_type_and_loads_as_empty()
    {
        var store = new MemoryRosterStore();
        var lines = new List<string>();
        var o = new RelayOptions { TokenKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) };
        var roster = new MachineRoster(o, Metrics(), new ListLogger(lines), store);
        await store.WriteAsync(roster.NameOf("octo-account"), Encoding.UTF8.GetBytes("{ secret-body-text"), null, default);

        await roster.ConnectedAsync("octo-account", Id(), "phone", "pwa");

        var line = Assert.Single(lines);
        Assert.Equal("roster copy unreadable, replaced on next write: JsonException", line);
        Assert.DoesNotContain("secret-body-text", line);
        Assert.DoesNotContain("octo-account", line);
        Assert.Empty(roster.Known("octo-account", _ => false)!);
    }

    sealed class ListLogger(List<string> lines) : Microsoft.Extensions.Logging.ILogger<MachineRoster>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception? e, Func<TState, Exception?, string> format) => lines.Add(format(state, e));
    }

    static RelayMetrics Metrics() => new(new TestMeterFactory(), () => 0);

    sealed class TestMeterFactory : System.Diagnostics.Metrics.IMeterFactory
    {
        public System.Diagnostics.Metrics.Meter Create(System.Diagnostics.Metrics.MeterOptions options) => new(options);
        public void Dispose() { }
    }

    sealed class ThrowingStore : IRosterStore
    {
        public Task<StoredRoster?> ReadAsync(string name, CancellationToken ct) => throw new IOException("down");
        public Task<string?> WriteAsync(string name, byte[] body, string? etag, CancellationToken ct) => throw new IOException("down");
        public Task<bool> DeleteAsync(string name, string etag, CancellationToken ct) => throw new IOException("down");
    }

    static string Id() => Convert.ToHexString(RandomNumberGenerator.GetBytes(Wire.IdBytes)).ToLowerInvariant();

    static (MachineRoster Roster, FakeTimeProvider Time) Replica(IRosterStore store, string key, FakeTimeProvider? time = null, Action<RosterOptions>? configure = null)
    {
        time ??= new FakeTimeProvider(DateTimeOffset.UtcNow);
        var o = new RelayOptions { TokenKey = key, Roster = { Time = time } };
        configure?.Invoke(o.Roster);
        return (new MachineRoster(o, Metrics(), NullLogger<MachineRoster>.Instance, store), time);
    }

    static RosterDocument Read(MemoryRosterStore store, MachineRoster roster, string account) =>
        JsonSerializer.Deserialize<RosterDocument>(store.ReadAsync(roster.NameOf(account), default).Result!.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    // A machine marked as it connected while the stored roster could not be read keeps the mark for the read that settles it.
    [Fact]
    public async Task A_mark_waits_out_a_store_that_cannot_be_read_and_is_kept_once_it_can()
    {
        var store = new FlakyStore { Down = true };
        var (roster, time) = Replica(store, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), configure: r => r.StoreTimeout = TimeSpan.FromMilliseconds(50));
        var host = Id();
        await roster.ConnectedAsync("1", host, "elsewhere", "host", firstToken: FirstTokens.Renewed);
        Assert.Null(roster.FirstToken("1", host));

        store.Down = false;
        time.Advance(TimeSpan.FromMinutes(1));
        await roster.FlushAsync();
        Assert.Equal(FirstTokens.Renewed, roster.FirstToken("1", host));
        Assert.Equal(FirstTokens.Renewed, Read(store.Inner, roster, "1").Machines.Single().FirstToken);
    }

    // A machine forgotten and back is new again, and a later read of the copy from before the forget does not take its mark away.
    [Fact]
    public async Task A_forgotten_machine_back_with_a_renewed_token_keeps_its_mark_over_an_older_stored_copy()
    {
        var store = new MemoryRosterStore();
        var (roster, time) = Replica(store, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        var host = Id();
        await roster.ConnectedAsync("1", host, "desk", "host");
        roster.Disconnected("1", host, "host");
        time.Advance(TimeSpan.FromSeconds(50));
        await roster.FlushAsync();
        time.Advance(TimeSpan.FromSeconds(11));
        Assert.Null(roster.Forget("1", host, _ => false));
        await roster.ConnectedAsync("1", host, "desk", "host", firstToken: FirstTokens.Renewed);
        Assert.Equal(FirstTokens.Renewed, roster.FirstToken("1", host));

        // The read due a minute after the first one, of the copy written before the forget.
        await roster.FlushAsync();
        Assert.Equal(FirstTokens.Renewed, roster.FirstToken("1", host));
    }

    // And the other way: one marked before it was forgotten, back with a fresh sign-in, does not take the old mark back from that copy.
    [Fact]
    public async Task A_forgotten_machine_back_with_a_fresh_sign_in_does_not_take_its_old_mark_back()
    {
        var store = new MemoryRosterStore();
        var (roster, time) = Replica(store, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        var host = Id();
        await roster.ConnectedAsync("1", host, "desk", "host", firstToken: FirstTokens.Renewed);
        roster.Disconnected("1", host, "host");
        time.Advance(TimeSpan.FromSeconds(50));
        await roster.FlushAsync();
        Assert.Equal(FirstTokens.Renewed, Read(store, roster, "1").Machines.Single().FirstToken);
        time.Advance(TimeSpan.FromSeconds(11));
        Assert.Null(roster.Forget("1", host, _ => false));
        await roster.ConnectedAsync("1", host, "desk", "host");

        await roster.FlushAsync();
        Assert.Null(roster.FirstToken("1", host));
    }

    // Two relays in a deploy: the draining one saw the machine's marked first connection, the next a later plain one. The mark is kept.
    [Fact]
    public async Task A_later_sighting_on_another_relay_does_not_take_away_the_first_connections_mark()
    {
        var store = new MemoryRosterStore();
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (draining, _) = Replica(store, key, time);
        var (next, _) = Replica(store, key, time);
        var host = Id();
        await draining.ConnectedAsync("1", host, "desk", "host", firstToken: FirstTokens.Renewed);
        draining.Disconnected("1", host, "host");
        await next.ConnectedAsync("1", Id(), "phone", "pwa");
        time.Advance(TimeSpan.FromSeconds(1));
        await next.ConnectedAsync("1", host, "desk", "host");
        next.Disconnected("1", host, "host");

        await draining.FlushAsync();
        await next.FlushAsync();
        Assert.Equal(FirstTokens.Renewed, next.FirstToken("1", host));
        Assert.Equal(FirstTokens.Renewed, Read(store, next, "1").Machines.Single(m => m.Id == host).FirstToken);
    }

    // Nor from another relay that still holds the copy from before the forget: the copy after it is a generation on, and decides.
    [Fact]
    public async Task Another_relay_holding_the_machine_from_before_its_forget_does_not_give_its_mark_back()
    {
        var store = new MemoryRosterStore();
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (a, _) = Replica(store, key, time);
        var (b, _) = Replica(store, key, time);
        var host = Id();
        await a.ConnectedAsync("1", host, "desk", "host", firstToken: FirstTokens.Renewed);
        a.Disconnected("1", host, "host");
        await a.FlushAsync();
        await b.ConnectedAsync("1", Id(), "phone", "pwa");
        Assert.Equal(FirstTokens.Renewed, b.Known("1", _ => false)!.Single(m => m.Id == host).FirstToken);

        time.Advance(TimeSpan.FromSeconds(31));
        Assert.Null(a.Forget("1", host, _ => false));
        await a.ConnectedAsync("1", host, "desk", "host");
        a.Disconnected("1", host, "host");
        await a.FlushAsync();
        time.Advance(TimeSpan.FromSeconds(61));
        await b.FlushAsync();
        time.Advance(TimeSpan.FromSeconds(61));
        await a.FlushAsync();

        Assert.Null(b.Known("1", _ => false)!.Single(m => m.Id == host).FirstToken);
        Assert.Null(a.FirstToken("1", host));
        Assert.Null(Read(store, a, "1").Machines.Single(m => m.Id == host).FirstToken);
    }

    // Back on a relay that has not yet read the account: its read of the forget makes the machine a generation on all the same.
    [Fact]
    public async Task A_machine_back_on_a_restarted_relay_before_its_first_read_is_still_a_generation_on()
    {
        var store = new MemoryRosterStore();
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (a, _) = Replica(store, key, time);
        var (b, _) = Replica(store, key, time);
        var host = Id();
        await a.ConnectedAsync("1", host, "desk", "host", firstToken: FirstTokens.Renewed);
        a.Disconnected("1", host, "host");
        await a.FlushAsync();
        await b.ConnectedAsync("1", Id(), "phone", "pwa");
        time.Advance(TimeSpan.FromSeconds(31));
        Assert.Null(a.Forget("1", host, _ => false));
        await a.FlushAsync();

        time.Advance(TimeSpan.FromSeconds(1));
        var (restarted, _) = Replica(store, key, time);
        await restarted.ConnectedAsync("1", host, "desk", "host");
        restarted.Disconnected("1", host, "host");
        await restarted.FlushAsync();
        time.Advance(TimeSpan.FromSeconds(61));
        await b.FlushAsync();

        Assert.NotNull(Read(store, restarted, "1").Machines.Single(m => m.Id == host).Rejoined);
        Assert.Null(b.Known("1", _ => false)!.Single(m => m.Id == host).FirstToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_host_leaving_presence_is_known_even_while_disconnect_or_replacement_bookkeeping_lags(bool replaced)
    {
        var (roster, _) = Replica(new MemoryRosterStore(), Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        var host = Id();
        await roster.ConnectedAsync("1", host, "desk", "host");
        if (replaced) { await roster.ConnectedAsync("1", host, "desk replacement", "host"); }
        var devices = new HashSet<string>(StringComparer.Ordinal) { host };
        Assert.Empty(roster.Known("1", devices.Contains)!);

        // The old hub could remove the slot before updating Online; an older replaced socket
        // can also keep that count above zero after the replacement leaves.
        devices.Remove(host);
        Assert.Contains(roster.Known("1", devices.Contains)!, m => m.Id == host);
        roster.Disconnected("1", host, "host");
        Assert.Contains(roster.Known("1", devices.Contains)!, m => m.Id == host);
        if (replaced) { roster.Disconnected("1", host, "host"); }
    }

    [Fact]
    public async Task A_host_in_a_reconnect_loop_costs_one_write_per_interval_and_a_reader_writes_nothing()
    {
        var store = new MemoryRosterStore();
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var (roster, time) = Replica(store, key);
        var host = Id();

        for (var i = 0; i < 50; i++)
        {
            await roster.ConnectedAsync("1", host, "desk", "host");
            roster.Disconnected("1", host, "host");
            await roster.FlushAsync();
        }
        Assert.Equal(1, store.Writes);

        time.Advance(TimeSpan.FromSeconds(31));
        await roster.FlushAsync();
        Assert.Equal(2, store.Writes);
        await roster.FlushAsync();
        Assert.Equal(2, store.Writes);

        // A phone opening the app reads the roster and writes nothing.
        var (reader, _) = Replica(store, key, time);
        await reader.ConnectedAsync("1", Id(), "phone", "pwa");
        time.Advance(TimeSpan.FromMinutes(1));
        await reader.FlushAsync();
        Assert.Equal(2, store.Writes);
        Assert.Equal([host], reader.Known("1", _ => false)!.Select(k => k.Id));
    }

    [Fact]
    public async Task An_online_hosts_last_seen_is_kept_current_in_storage_every_refresh_interval()
    {
        var store = new MemoryRosterStore();
        var (roster, time) = Replica(store, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        var host = Id();
        await roster.ConnectedAsync("1", host, "desk", "host");
        await roster.FlushAsync();
        var first = Read(store, roster, "1").Machines.Single().LastSeen;

        time.Advance(TimeSpan.FromMinutes(11));
        await roster.FlushAsync();

        Assert.Equal(first + TimeSpan.FromMinutes(11), Read(store, roster, "1").Machines.Single().LastSeen);
    }

    [Fact]
    public async Task A_forget_on_one_replica_is_not_undone_by_a_stale_copy_on_another()
    {
        var store = new MemoryRosterStore();
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (old, _) = Replica(store, key, time);
        var (next, _) = Replica(store, key, time);
        var gone = Id();
        var stays = Id();
        await old.ConnectedAsync("1", Id(), "app", "app");
        await old.ConnectedAsync("1", gone, "desk", "host");
        old.Disconnected("1", gone, "host");
        await old.FlushAsync(all: true);

        // Mid-deploy: the new replica loads, a person forgets there; the old one still holds the
        // machine, sees another host leave, and writes last, against a copy that has changed.
        await next.ConnectedAsync("1", Id(), "phone", "pwa");
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(next.Forget("1", gone, _ => false));
        await next.FlushAsync(all: true);
        await old.ConnectedAsync("1", stays, "laptop", "host");
        time.Advance(TimeSpan.FromSeconds(1));
        old.Disconnected("1", stays, "host");
        await old.FlushAsync(all: true);

        var doc = Read(store, next, "1");
        Assert.Equal([stays], doc.Machines.Select(m => m.Id));
        Assert.Contains(gone, doc.Forgotten.Keys);
        Assert.Equal([stays], old.Known("1", _ => false)!.Select(k => k.Id));
    }

    [Fact]
    public async Task A_store_that_is_down_delays_admission_only_briefly_and_the_roster_is_written_once_it_is_back()
    {
        var store = new FlakyStore();
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var (roster, time) = Replica(store, key, configure: o => o.StoreTimeout = TimeSpan.FromMilliseconds(200));
        store.Down = true;
        var host = Id();

        await roster.ConnectedAsync("1", host, "desk", "host");
        await roster.FlushAsync();
        Assert.Equal(0, store.Inner.Count);

        store.Down = false;
        time.Advance(TimeSpan.FromSeconds(31));
        await roster.FlushAsync();
        Assert.Equal(1, store.Inner.Count);
    }

    [Fact]
    public async Task A_forget_is_not_undone_by_a_stale_copy_even_once_its_marker_is_gone()
    {
        var store = new MemoryRosterStore();
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        void Few(RosterOptions o) { o.MaxForgotten = 2; o.MaxForgetsPerMinute = 100; }
        var (old, _) = Replica(store, key, time, Few);
        var (next, _) = Replica(store, key, time, Few);
        var gone = Id();
        await old.ConnectedAsync("1", Id(), "app", "app");
        await old.ConnectedAsync("1", gone, "desk", "host");
        old.Disconnected("1", gone, "host");
        await old.FlushAsync(all: true);

        // The new relay forgets it, then more machines than it keeps markers for.
        await next.ConnectedAsync("1", Id(), "phone", "pwa");
        var others = Enumerable.Range(0, 3).Select(_ => Id()).ToList();
        foreach (var o in others) { await next.ConnectedAsync("1", o, "other", "host"); next.Disconnected("1", o, "host"); }
        foreach (var id in others.Prepend(gone))
        {
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.Null(next.Forget("1", id, _ => false));
        }
        await next.FlushAsync(all: true);
        Assert.DoesNotContain(gone, Read(store, next, "1").Forgotten.Keys);

        // The old relay, still holding it, writes against a copy that has changed.
        var seen = Id();
        await old.ConnectedAsync("1", seen, "laptop", "host");
        old.Disconnected("1", seen, "host");
        await old.FlushAsync(all: true);

        Assert.Equal([seen], Read(store, next, "1").Machines.Select(m => m.Id));
        Assert.Equal([seen], old.Known("1", _ => false)!.Select(k => k.Id));
    }

    [Fact]
    public async Task A_reader_admitted_while_the_store_was_down_is_told_the_list_once_it_is_back()
    {
        var store = new FlakyStore();
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var (writer, _) = Replica(store.Inner, key);
        var host = Id();
        await writer.ConnectedAsync("1", host, "desk", "host");
        writer.Disconnected("1", host, "host");
        await writer.FlushAsync(all: true);

        var (roster, _) = Replica(store, key, configure: o => o.StoreTimeout = TimeSpan.FromMilliseconds(200));
        var told = new List<string>();
        roster.Changed = account => { lock (told) { told.Add(account); } return Task.CompletedTask; };
        store.Down = true;
        await roster.ConnectedAsync("1", Id(), "phone", "pwa");
        // Not an empty list, which a device would take as every offline machine forgotten.
        Assert.Null(roster.Known("1", _ => false));
        await roster.FlushAsync();
        Assert.Empty(told);

        store.Down = false;
        await roster.FlushAsync();

        Assert.Equal(["1"], told);
        Assert.Equal([host], roster.Known("1", _ => false)!.Select(k => k.Id));
        // Read, not written: the phone changed nothing.
        Assert.Equal(1, store.Inner.Writes);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_relay_tells_an_accounts_devices_when_its_stored_list_arrives_late()
    {
        var store = new FlakyStore();
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var (writer, _) = Replica(store.Inner, key);
        var host = Id();
        await writer.ConnectedAsync("1", host, "desk", "host");
        writer.Disconnected("1", host, "host");
        await writer.FlushAsync(all: true);
        store.Down = true;
        await using var relay = await TestRelay.StartAsync(o =>
        {
            o.TokenKey = key;
            o.Roster.Store = store;
            o.Roster.StoreTimeout = TimeSpan.FromMilliseconds(200);
            o.Roster.FlushEvery = TimeSpan.FromMilliseconds(100);
        });
        var phone = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "phone", "pwa");
        Assert.Null(phone.Relay.Known);

        store.Down = false;

        await UntilKnownAsync(phone, host);
    }

    [Fact]
    public async Task A_write_cut_short_by_shutdown_is_made_by_the_final_flush()
    {
        var store = new FlakyStore();
        var (roster, _) = Replica(store, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), configure: o => o.StoreTimeout = TimeSpan.FromSeconds(30));
        var host = Id();
        await roster.ConnectedAsync("1", Id(), "phone", "pwa");
        await roster.ConnectedAsync("1", host, "desk", "host");
        roster.Disconnected("1", host, "host");
        store.HoldWrites = true;
        using var stopping = new CancellationTokenSource();

        var periodic = roster.FlushAsync(ct: stopping.Token);
        await Wait.UntilAsync(() => store.WritesHeld > 0, "a write under way");
        stopping.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => periodic);
        store.HoldWrites = false;
        await roster.FlushAsync(all: true);

        Assert.Equal([host], Read(store.Inner, roster, "1").Machines.Select(m => m.Id));
    }

    [Fact]
    public async Task Reconnecting_does_not_buy_a_fresh_allowance_of_forgets()
    {
        var (roster, _) = Replica(new MemoryRosterStore(), Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), configure: o => o.MaxForgetsPerMinute = 2);
        var nobody = Id();
        await roster.ConnectedAsync("1", "phone", "phone", "pwa");
        Assert.Equal("not-found", roster.Forget("1", nobody, _ => false));
        Assert.Equal("not-found", roster.Forget("1", nobody, _ => false));
        roster.Disconnected("1", "phone", "pwa");
        await roster.FlushAsync();

        await roster.ConnectedAsync("1", "phone", "phone", "pwa");

        Assert.Equal("rate-limited", roster.Forget("1", nobody, _ => false));
    }

    [Fact]
    public async Task A_relay_that_read_before_another_wrote_its_last_reads_again_and_tells_its_devices()
    {
        var store = new MemoryRosterStore();
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (old, _) = Replica(store, key, time);
        var (next, _) = Replica(store, key, time);
        var gone = Id();
        var later = Id();
        await old.ConnectedAsync("1", Id(), "app", "app");
        await old.ConnectedAsync("1", gone, "desk", "host");
        old.Disconnected("1", gone, "host");
        await old.FlushAsync(all: true);

        // The new relay reads with only a phone of the account on it...
        var told = 0;
        next.Changed = _ => { Interlocked.Increment(ref told); return Task.CompletedTask; };
        await next.ConnectedAsync("1", Id(), "phone", "pwa");
        Assert.Equal([gone], next.Known("1", _ => false)!.Select(k => k.Id));
        // ...then the old one, handing over, forgets one machine and sees another leave, and
        // writes its last.
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(old.Forget("1", gone, _ => false));
        await old.ConnectedAsync("1", later, "laptop", "host");
        old.Disconnected("1", later, "host");
        await old.FlushAsync(all: true);

        await next.FlushAsync();
        Assert.Equal(0, told);
        time.Advance(TimeSpan.FromSeconds(61));
        await next.FlushAsync();

        Assert.Equal(1, told);
        Assert.Equal([later], next.Known("1", _ => false)!.Select(k => k.Id));
        // Read, not written: nothing changed there.
        Assert.Equal(2, store.Writes);
    }

    [Fact]
    public async Task A_stored_copy_that_cannot_be_read_is_replaced_not_trusted()
    {
        var store = new MemoryRosterStore();
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var (roster, _) = Replica(store, key);
        await store.WriteAsync(roster.NameOf("1"), Encoding.UTF8.GetBytes("{not json"), null, default);
        var host = Id();

        await roster.ConnectedAsync("1", host, "desk", "host");
        await roster.FlushAsync();

        Assert.Equal([host], Read(store, roster, "1").Machines.Select(m => m.Id));
    }

    sealed class FlakyStore : IRosterStore
    {
        public readonly MemoryRosterStore Inner = new();
        public volatile bool Down;
        // Writes wait, until cancelled, while this is set.
        public volatile bool HoldWrites;
        public int WritesHeld;

        public async Task<StoredRoster?> ReadAsync(string name, CancellationToken ct)
        {
            if (Down) { await Task.Delay(Timeout.Infinite, ct); }
            return await Inner.ReadAsync(name, ct);
        }

        public async Task<string?> WriteAsync(string name, byte[] body, string? etag, CancellationToken ct)
        {
            if (HoldWrites)
            {
                Interlocked.Increment(ref WritesHeld);
                await Task.Delay(Timeout.Infinite, ct);
            }
            return Down ? throw new IOException("down") : await Inner.WriteAsync(name, body, etag, ct);
        }

        public Task<bool> DeleteAsync(string name, string etag, CancellationToken ct) =>
            Down ? throw new IOException("down") : Inner.DeleteAsync(name, etag, ct);
    }
}
