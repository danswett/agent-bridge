using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Load;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using WireLoad = AgentBridge.Protocol.MachineLoad;

// read_machine_load (owner, m232): this user's agents read a machine's load, this machine's from its own sampler and another host's
// only over the end-to-end channel, where that host answers a pinned host of the account as it answers the person's devices.
[Trait("Category", "Network")]
public sealed class MachineLoadReadsTests : IAsyncLifetime
{
    readonly Fixture f = new();
    readonly FakeTimeProvider time = new(DateTimeOffset.UtcNow);
    readonly string folder = Path.Combine(Path.GetTempPath(), "abload-" + Guid.NewGuid().ToString("N")[..8]);
    TestRelay relay = null!;
    SessionSource source = null!;
    string token = null!;

    public async Task InitializeAsync()
    {
        source = new SessionSource(f.Options(), f.Processes, TimeProvider.System);
        await source.RefreshAsync();
        relay = await TestRelay.StartAsync();
        token = relay.TokenFor(1, "octo");
    }

    public async Task DisposeAsync()
    {
        await relay.DisposeAsync();
        await source.DisposeAsync();
        f.Dispose();
        try { Directory.Delete(folder, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    static JsonElement Body(object value) => JsonSerializer.SerializeToElement(value);

    // A host that shares its load (or not), enforcing pins, with the reader pinned as a host of the account.
    async Task<(Device Device, RemoteAuthorization Trust)> DeskAsync(Device reader, bool shares)
    {
        var desk = await relay.ConnectAsync(token, "Desk", "host");
        var pins = new TrustedPeerStore(folder, desk.Key.Public, () => desk.Relay.AccountId, time);
        pins.Reset();
        var trust = new RemoteAuthorization(true, pins, time);
        trust.Attach(desk.Hub);
        pins.Put(reader.Key.Public, TrustedPeerStore.Host, time.GetUtcNow().AddHours(1));
        var report = new ProcessLoadReport(DateTimeOffset.UtcNow, new(4, 25.5, 400, TotalMemoryBytes: 1000), new Dictionary<string, AgentBridge.Host.Core.Load.SessionLoad>());
        var service = new SessionService(source, new MachineInfo(desk.Id, "Desk", "windows", "0.1.0"))
        { LoadEnabled = () => shares, Load = new LoadService(source, () => report, () => shares) };
        desk.Hub.JsonOptions = ProtocolJson.Options;
        desk.Hub.Handler = trust.Handler(service);
        await reader.Relay.WaitForPeerAsync(p => p.Id == desk.Id, TimeSpan.FromSeconds(10));
        return (desk, trust);
    }

    [Fact]
    public async Task Another_pinned_hosts_load_is_read_over_the_end_to_end_channel()
    {
        var laptop = await relay.ConnectAsync(token, "Laptop", "host");
        var (desk, trust) = await DeskAsync(laptop, shares: true);
        using var _ = trust;
        var reads = new MachineLoadReads(laptop.Id, () => null);
        reads.Attach(laptop.Relay, laptop.Hub);

        var read = JsonSerializer.SerializeToElement(await reads.ReadAsync(Body(new { machine = desk.Id.ToUpperInvariant() })), ProtocolJson.Options);

        Assert.Equal(desk.Id, read.GetProperty("machine").GetString());
        var load = read.GetProperty("load").Deserialize<WireLoad>(ProtocolJson.Options)!;
        Assert.Equal((25.5, 4), (load.Cpu!.Percent!.Value, load.Cpu.Cores!.Value));
        Assert.Equal((1000L, 400L), (load.Memory!.TotalBytes!.Value, load.Memory.AvailableBytes!.Value));
        Assert.Equal(0, laptop.Hub.ChannelCount);
    }

    [Fact]
    public async Task A_host_that_does_not_share_its_load_is_refused_not_guessed()
    {
        var laptop = await relay.ConnectAsync(token, "Laptop", "host");
        var (desk, trust) = await DeskAsync(laptop, shares: false);
        using var _ = trust;
        var reads = new MachineLoadReads(laptop.Id, () => null);
        reads.Attach(laptop.Relay, laptop.Hub);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => reads.ReadAsync(Body(new { machine = desk.Id })));
        Assert.Equal("refused: that machine does not share its load, or is too old to", refused.Message);
    }

    // The record fits a channel message; wrapped for the pipe it may not, so the smallest sessions go and it is partial.
    [Fact]
    public void An_answer_too_large_for_the_pipe_drops_the_smallest_sessions_and_says_partial()
    {
        var sessions = Enumerable.Range(0, 200).Select(i => new AgentBridge.Protocol.SessionLoad
        { Session = $"{i:D3}" + new string('s', 400), WorkingSetBytes = 1000 + i, State = SessionLoadState.Fresh }).ToArray();
        var load = new WireLoad { State = MachineLoadState.Fresh, Sessions = sessions };
        var answer = JsonSerializer.SerializeToElement(MachineLoadReads.Answer(new string('a', 32), load), ProtocolJson.Options);
        Assert.True(ProtocolJson.ByteCount(new { re = long.MaxValue, ok = true, result = answer }) <= SecureChannel.MaxMessageBytes);
        var kept = answer.GetProperty("load");
        Assert.Equal("partial", kept.GetProperty("state").GetString());
        var ids = kept.GetProperty("sessions").EnumerateArray().Select(s => s.GetProperty("session").GetString()!).ToArray();
        Assert.InRange(ids.Length, 1, 199);
        Assert.Contains(ids, s => s.StartsWith("199", StringComparison.Ordinal));
        Assert.DoesNotContain(ids, s => s.StartsWith("000", StringComparison.Ordinal));
    }

    // One deadline for the whole remote read, inside the pipe call's own: a host that never answers is unavailable, not a hang.
    [Fact]
    public async Task A_host_that_never_answers_is_unavailable_within_the_reads_deadline()
    {
        var laptop = await relay.ConnectAsync(token, "Laptop", "host");
        var desk = await relay.ConnectAsync(token, "Desk", "host");
        var never = new TaskCompletionSource<object?>();
        desk.Hub.Handler = (_, _, _) => never.Task;
        await laptop.Relay.WaitForPeerAsync(p => p.Id == desk.Id, TimeSpan.FromSeconds(10));
        var reads = new MachineLoadReads(laptop.Id, () => null) { Wait = TimeSpan.FromSeconds(1) };
        reads.Attach(laptop.Relay, laptop.Hub);

        var unavailable = await Assert.ThrowsAsync<InvalidOperationException>(() => reads.ReadAsync(Body(new { machine = desk.Id })).WaitAsync(TimeSpan.FromSeconds(8)));
        Assert.StartsWith("unavailable:", unavailable.Message);
        never.TrySetResult(null);
    }

    // An agent of this user reads it over the pipe (load.read); a host without the reader says so.
    [Fact]
    public async Task An_agent_reads_a_machines_load_over_the_pipe()
    {
        var me = new string('a', 32);
        var root = Directory.CreateDirectory(Path.Combine(folder, "pipe")).FullName;
        Func<IProtocolChannel, string, JsonElement, Task<object?>> Handle(MachineLoadReads? reads) => LocalApi.Handler(new SessionService(null!, new MachineInfo(me, "Test", "windows", "0.1.0")), null!,
            new FixedCallerGuard(new Caller(CallerKind.Agent, "fixture")), loadReads: reads);
        var endpoint = LocalEndpoint.For(root);
        await using (LocalServer.Start(endpoint, Handle(new MachineLoadReads(me, () => new WireLoad { State = MachineLoadState.Partial }))))
        await using (var channel = await LocalClient.ConnectAsync(endpoint))
        {
            var read = await channel.CallAsync(MachineLoadReads.Op, new { });
            Assert.Equal("partial", read.GetProperty("load").GetProperty("state").GetString());
        }
        await using (LocalServer.Start(endpoint, Handle(null)))
        await using (var channel = await LocalClient.ConnectAsync(endpoint))
        {
            var refused = await Assert.ThrowsAnyAsync<Exception>(() => channel.CallAsync(MachineLoadReads.Op, new { }));
            Assert.Contains("isn't available on this host", refused.Message);
        }
    }

    [Fact]
    public async Task This_machines_load_comes_from_its_own_sampler_and_anything_else_is_refused_plainly()
    {
        var me = new string('a', 32);
        var record = new WireLoad { State = MachineLoadState.Fresh };
        var reads = new MachineLoadReads(me, () => record);
        var mine = JsonSerializer.SerializeToElement(await reads.ReadAsync(Body(new { })), ProtocolJson.Options);
        Assert.Equal((me, "fresh"), (mine.GetProperty("machine").GetString(), mine.GetProperty("load").GetProperty("state").GetString()));

        var off = new MachineLoadReads(me, () => null);
        Assert.Equal("refused: this machine does not share its load (load.enabled is off)",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => off.ReadAsync(Body(new { machine = me })))).Message);
        Assert.StartsWith("unavailable:", (await Assert.ThrowsAsync<InvalidOperationException>(() => reads.ReadAsync(Body(new { machine = new string('b', 32) })))).Message);
        foreach (var bad in new object[] { new { machine = "desk" }, new { machine = 7 }, new { other = 1 } })
        { await Assert.ThrowsAsync<ArgumentException>(() => reads.ReadAsync(Body(bad))); }

        var laptop = await relay.ConnectAsync(token, "Laptop", "host");
        reads.Attach(laptop.Relay, laptop.Hub);
        var phone = await relay.ConnectAsync(token, "Phone", "pwa");
        await laptop.Relay.WaitForPeerAsync(p => p.Id == phone.Id, TimeSpan.FromSeconds(10));
        Assert.Equal("refused: that machine is not an online host of this account",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => reads.ReadAsync(Body(new { machine = phone.Id })))).Message);
    }
}
