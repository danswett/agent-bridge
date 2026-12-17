using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// load.read (read_machine_load; owner, m232): a machine's load figures (CPU, memory, the heaviest sessions) for this user's agents. This
// machine's come from its own sampler; another's only over the end-to-end channel, from that host's load.get, which answers a pinned
// host of the account as it answers the person's devices (RemoteAuthorization). Never from the roster or the relay, and only while
// that machine shares its load (load.enabled). Read-only: nothing here asks a host to do anything.
public sealed class MachineLoadReads(string me, Func<MachineLoad?> local)
{
    public const string Op = "load.read";

    sealed record Link(RelayClient Relay, ChannelHub Hub);
    Link? link;

    public RemoteAuthorization? Trust { get; init; }
    // The whole remote read (open, hello, load.get), inside the 15 s a pipe call waits (McpHost), so a slow host is refused, not lost.
    public TimeSpan Wait { get; init; } = TimeSpan.FromSeconds(12);

    public void Attach(RelayClient? relay, ChannelHub? hub) => Volatile.Write(ref link, relay is null || hub is null ? null : new Link(relay, hub));

    public async Task<object> ReadAsync(JsonElement data, CancellationToken ct = default)
    {
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Any(p => p.Name != "machine")
            || data.EnumerateObject().Count() > 1
            || data.TryGetProperty("machine", out var pin) && (pin.ValueKind != JsonValueKind.String || !Wire.IsDeviceId(pin.GetString())))
        { throw new ArgumentException($"{Op} takes {{}} or {{\"machine\": \"<device id>\"}}"); }
        var machine = data.TryGetProperty("machine", out var m) ? m.GetString()!.ToLowerInvariant() : me;
        if (machine == me)
        {
            return Answer(machine, local() ?? throw new InvalidOperationException("refused: this machine does not share its load (load.enabled is off)"));
        }
        if (Volatile.Read(ref link) is not { } l) { throw new InvalidOperationException("unavailable: this host is not connected to the relay"); }
        if (l.Relay.Presence.FirstOrDefault(p => p.Id == machine) is not { Kind: UsagePeers.HostKind }
            || Trust?.HasRole(machine, TrustedPeerStore.Host) == false)
        { throw new InvalidOperationException("refused: that machine is not an online host of this account"); }
        // One deadline over the whole read, sends included: the read runs on, bounded by its own steps' timeouts, and closes its channel
        // itself, but the caller is answered when the deadline passes.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Wait);
        var read = RemoteAsync(l, machine, deadline.Token);
        try { return await read.WaitAsync(Wait, ct); }
        catch (TimeoutException)
        {
            _ = read.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            throw new InvalidOperationException("unavailable: that machine did not answer in time");
        }
    }

    async Task<object> RemoteAsync(Link l, string machine, CancellationToken ct)
    {
        SecureChannel? ch = null;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        TimeSpan Left() => Wait - System.Diagnostics.Stopwatch.GetElapsedTime(started) is { } left && left > TimeSpan.Zero ? left : throw new TimeoutException();
        try
        {
            try { ch = await l.Hub.OpenAsync(machine, Left()); }
            catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException)
            { throw new InvalidOperationException("unavailable: that machine could not be reached"); }
            // The handshake proved the key behind the device id; a peer that is not a host, or not a pinned one, is not asked.
            if (ch.PeerKind != UsagePeers.HostKind || Trust?.HasRole(ch, TrustedPeerStore.Host) == false)
            { throw new InvalidOperationException("refused: that machine is not a pinned host of this account"); }
            var hello = Result<HelloResult>(await ch.RequestAsync(Ops.Hello, new { }, Left(), ct));
            if (hello.Machine?.Id != machine) { throw new InvalidOperationException("refused: that machine answered as another"); }
            if (hello.Capabilities?.Contains(Capabilities.Load) != true)
            { throw new InvalidOperationException("refused: that machine does not share its load, or is too old to"); }
            return Answer(machine, Result<MachineLoad>(await ch.RequestAsync("load.get", new { }, Left(), ct)));
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        { throw new InvalidOperationException("unavailable: that machine did not answer in time"); }
        catch (JsonException) { throw new InvalidOperationException("unavailable: that machine's answer was not a load record"); }
        // Not waited for: its Close goes out when the relay takes it, and the channel is then forgotten.
        finally { if (ch is not null) { _ = l.Hub.CloseAsync(ch); } }
    }

    // The record fits a channel message, the pipe's answer wraps it: the smallest sessions go until the whole response fits, and a
    // record cut so is partial, as LoadService cuts it.
    internal static object Answer(string machine, MachineLoad load)
    {
        while (ProtocolJson.ByteCount(new { re = long.MaxValue, ok = true, result = new { machine, load } }) > SecureChannel.MaxMessageBytes && load.Sessions.Count > 0)
        {
            load = load with { Sessions = [.. load.Sessions.OrderByDescending(s => s.WorkingSetBytes).SkipLast(1)],
                State = load.State == MachineLoadState.Fresh ? MachineLoadState.Partial : load.State };
        }
        return new { machine, load };
    }

    static T Result<T>(JsonElement response) where T : class =>
        response.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True && response.TryGetProperty("result", out var result)
            ? result.Deserialize<T>(ProtocolJson.Options) ?? throw new JsonException("no result")
            : throw new InvalidOperationException("refused: that machine would not give its load");
}
