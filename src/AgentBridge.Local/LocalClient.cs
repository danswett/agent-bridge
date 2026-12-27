using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Local;

// The host refused this process (another user, or a different elevation), and said why.
// Code is PeerRefusal's when the host sent one (null from an older host).
public sealed class LocalRefusedException(string reason, string? code = null) : IOException(reason)
{
    public string? Code { get; } = code;
}

// No host is listening for this profile: it is not running, or is still starting.
public sealed class HostNotRunningException(string message, Exception? inner = null) : IOException(message, inner);

// The app's end of the local API.
public static class LocalClient
{
    // Connects and checks the host took this process: a refused one hears why in the first
    // event, before any response, and gets LocalRefusedException.
    public static async Task<LocalChannel> ConnectAsync(LocalEndpoint endpoint, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var stream = await ConnectStreamAsync(endpoint, timeout ?? TimeSpan.FromSeconds(2), ct);
        var channel = new LocalChannel(stream, "host", "host", "host", null, ProtocolJson.Options);
        channel.Start();
        return channel;
    }

    // The connection alone, with nothing reading it. Tests that speak frames by hand need it:
    // a channel's reader disposes the stream as soon as the host hangs up, which raced their
    // own writes to the host.
    // peerUid: how a test reads the Unix peer's user (the kernel's answer when absent).
    internal static async Task<Stream> ConnectStreamAsync(LocalEndpoint endpoint, TimeSpan wait, CancellationToken ct = default, Func<Socket, uint?>? peerUid = null)
    {
        Stream stream;
        if (OperatingSystem.IsWindows())
        {
            // Not CurrentUserOnly: it compares the pipe's owner with this token's owner, which is
            // Administrators in an elevated shell, so the same user elevated was shut out (#9085).
            // The server process's user is checked after the connect instead.
            // Identification, not the default Impersonation: a same-user host at medium integrity
            // must not be able to act with an elevated client's token. The host reads the client's
            // user from its process, so it never needs to impersonate.
            var pipe = new NamedPipeClientStream(".", endpoint.Address, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
            try
            {
                await ConnectPipeAsync(pipe, wait, ct);
            }
            catch (Exception e) when (e is OperationCanceledException or TimeoutException or IOException && !ct.IsCancellationRequested)
            {
                await pipe.DisposeAsync();
                throw new HostNotRunningException($"the {Product.HostName} is not running for this profile", e);
            }
            catch (UnauthorizedAccessException e)
            {
                await pipe.DisposeAsync();
                throw PipeOwnerRefusal(e);
            }
            if (PeerPolicy.RefuseServer(WindowsPeers.ServerUser(pipe), WindowsPeers.CurrentUser()) is { } refused)
            {
                await pipe.DisposeAsync();
                throw new LocalRefusedException(refused.Reason, refused.Code);
            }
            stream = pipe;
        }
        else
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try { await socket.ConnectAsync(new UnixDomainSocketEndPoint(endpoint.Address), ct).AsTask().WaitAsync(wait, ct); }
            catch (Exception e) when (e is SocketException or TimeoutException)
            {
                socket.Dispose();
                throw new HostNotRunningException($"the {Product.HostName} is not running for this profile", e);
            }
            // Another user's process could have listened where this one connects: the host must be this user, as the Windows pipe's owner check makes it.
            try { UnixPeer.Require((peerUid ?? UnixPeer.PeerUid)(socket), UnixPeer.CurrentUid()); }
            catch (LocalRefusedException) { socket.Dispose(); throw; }
            stream = new NetworkStream(socket, ownsSocket: true);
        }
        return stream;
    }

    // How often a client waiting for the host's pipe looks for it again.
    static readonly TimeSpan PipePoll = TimeSpan.FromMilliseconds(25);

    // NamedPipeClientStream.ConnectAsync is Connect on a thread-pool thread, and while no host
    // is listening Connect spins there for the whole wait. The app looks again every couple of
    // seconds while its host is down, and its tests run many such waits at once: on a CI
    // runner they held every pool thread, and everything else waited seconds for one (a 100 ms
    // retry ran after 4 s, a running host's pipe was given up on after 300 ms, App.Tests timed
    // out). So each attempt is Connect(0), which returns at once when there is no pipe, and
    // the wait between attempts holds no thread. Throws TimeoutException once wait has passed.
    [SupportedOSPlatform("windows")]
    static async Task ConnectPipeAsync(NamedPipeClientStream pipe, TimeSpan wait, CancellationToken ct)
    {
        // Infinite (-1 ms) waits for the host or cancellation, as CancelAfter did.
        var deadline = wait == Timeout.InfiniteTimeSpan ? long.MaxValue : Environment.TickCount64 + (long)wait.TotalMilliseconds;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                pipe.Connect(0);
                return;
            }
            catch (TimeoutException) when (Environment.TickCount64 < deadline) { }
            await Task.Delay(PipePoll, ct);
        }
    }

    // Sends a request and returns its result, or throws HostError with the host's reason. progress:
    // as IClientChannel.RequestAsync.
    public static async Task<JsonElement> CallAsync(this IClientChannel channel, string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null) =>
        Result(await channel.RequestAsync(op, data ?? new { }, timeout, ct, progress));

    // The same, with where the response came among the events (IClientChannel.RequestOrderedAsync).
    public static async Task<(JsonElement Result, long EventsBefore)> CallOrderedAsync(this IClientChannel channel, string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var (response, before) = await channel.RequestOrderedAsync(op, data ?? new { }, timeout, ct);
        return (Result(response), before);
    }

    static JsonElement Result(JsonElement response)
    {
        if (response.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
        {
            return response.TryGetProperty("result", out var result) ? result : default;
        }
        throw HostErrorException.Of(response);
    }

    public static async Task<T> CallAsync<T>(this IClientChannel channel, string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null)
    {
        var result = await channel.CallAsync(op, data, timeout, ct, progress);
        return result.Deserialize<T>(ProtocolJson.Options) ?? throw new HostErrorException($"{op} returned nothing");
    }

    // A host record, read as a client reads one (Received, v1-sessions.md "Malformed records").
    public static async Task<T> ReadAsync<T>(this IClientChannel channel, string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null) where T : class =>
        Received.Read<T>(await channel.CallAsync(op, data, timeout, ct, progress));

    // hello, the first request on every connection. A host that refused this process closes
    // the pipe after saying why; that reason is what the caller gets. changes: ask the host to
    // send hello.changed on this channel when what it says changes (Capabilities.HelloChanged);
    // a host without it ignores the ask.
    public static async Task<HelloResult> HelloAsync(this IClientChannel channel, CancellationToken ct = default, bool changes = false)
    {
        // Read as any host record is (Received): a machine without a readable id or protocol is
        // refused, any other field it cannot read is absent.
        try { return await channel.ReadAsync<HelloResult>(Ops.Hello, changes ? new { changes = true } : null, ct: ct); }
        catch (Exception e) when (e is IOException or HostErrorException && Refusal(channel) is { } refused) { throw refused; }
    }

    // The pipe's access list refused the connect: another user's pipe, or an unelevated process
    // reaching an elevated host (#9085).
    internal static LocalRefusedException PipeOwnerRefusal(UnauthorizedAccessException e) => new(
        $"the host's pipe belongs to another user, or the host runs as administrator and this process does not; start the host as the signed-in user ({e.Message})",
        PeerRefusal.PipeOwner);

    static LocalRefusedException? Refusal(IClientChannel channel)
    {
        while (channel.Events.TryRead(out var e))
        {
            if (e.Name == LocalServer.RefusedEvent && e.Data.ValueKind == JsonValueKind.Object && e.Data.TryGetProperty("reason", out var r) && r.GetString() is { } reason)
            {
                var code = e.Data.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                return new LocalRefusedException(reason, code);
            }
        }
        return null;
    }
}

// The host answered a request with ok: false. Not a lost response: the request was received
// and turned down, so resending it changes nothing.
public sealed class HostErrorException(string reason, IReadOnlyList<string>? inTurn = null) : Exception(reason)
{
    // #9044: the sessions the host said were in a turn (inTurn); null when it named none, which is unknown, never 'no session in a turn'.
    public IReadOnlyList<string>? InTurn { get; } = inTurn;

    public static HostErrorException Of(JsonElement response) =>
        new(response.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String ? error.GetString()! : "the host failed the request", InTurnOf(response));

    // Read only as a whole: a list that is absent, empty or holds anything but session ids is unknown.
    static IReadOnlyList<string>? InTurnOf(JsonElement response)
    {
        if (!response.TryGetProperty("inTurn", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0) { return null; }
        var ids = new List<string>();
        foreach (var id in list.EnumerateArray())
        {
            if (id.ValueKind != JsonValueKind.String || ReadOrNull(id) is not { Length: > 0 } s) { return null; }
            ids.Add(s);
        }
        return ids;
    }

    // A lone surrogate is valid JSON but not a readable string: the whole list is unknown, the error stays a host error.
    static string? ReadOrNull(JsonElement id)
    {
        try { return id.GetString(); }
        catch (InvalidOperationException) { return null; }
    }
}
