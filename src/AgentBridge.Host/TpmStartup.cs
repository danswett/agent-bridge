using System.Net.Sockets;
using AgentBridge.Local;
using AgentBridge.Transport;

namespace AgentBridge.Host;

internal static class TpmStartup
{
    public static Task<Identity> LoadAsync(string profile, string folder, Action<string> log, CancellationToken ct, string? pathCheck = null) =>
        WaitAsync((report, cancel) => Identity.LoadWhenReadyAsync(profile, report, ct: cancel),
            handler => LocalServer.Start(LocalEndpoint.For(folder), (_, _, _) => handler(), log), log, ct, pathCheck);

    internal static async Task<Identity> WaitAsync(Func<Action<string?>, CancellationToken, Task<Identity>> load,
        Func<Func<Task<object?>>, IAsyncDisposable> listen, Action<string> log, CancellationToken ct, string? pathCheck = null)
    {
        IAsyncDisposable? listener = null;
        try
        {
            return await load(problem =>
            {
                if (problem is null) { return; }
                if (pathCheck is not null) { problem += "; " + pathCheck; }
                log(problem);
                ct.ThrowIfCancellationRequested();
                // No synthetic identity or capabilities: the existing app connection displays
                // the protocol error, and all actions and credential reads stay refused.
                try { listener ??= listen(() => Task.FromException<object?>(new InvalidOperationException(problem))); }
                catch (Exception e) when (e is not EndpointInUseException && e is SocketException or ArgumentException or IOException or UnauthorizedAccessException)
                { log($"startup local API unavailable: {e.Message}"); }
            }, ct);
        }
        finally { if (listener is not null) { await listener.DisposeAsync(); } }
    }
}
