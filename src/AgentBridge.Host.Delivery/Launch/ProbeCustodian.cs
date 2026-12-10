using System.Globalization;
using AgentBridge.Host.Core.DevBox;
using AgentBridge.Host.Core.Usage;

namespace AgentBridge.Host.Delivery.Launch;

// Keeps a standalone Codex app-server for the host that asked for it (#6729), run as
// `--probe-custodian <lease file> <ceiling ms> <program> <arguments...>` from the copied runtime, so an
// update ending the host and its package ends neither this nor Codex. It holds the probe's lease from
// before Codex starts until after it ends, relays Codex's lines both ways, and closes Codex's input
// when the host closes its own (Close), or, the host gone first, once Codex has had its ceiling. It
// never ends Codex: one ended mid-refresh can lose the rotated token (spike #197, E4).
internal static class ProbeCustodian
{
    // Never in Codex's UTF-8 input: the host's own close, as against the end of a host that went.
    public const byte Close = 0xFF;

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length < 3 || !long.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ceilingMs)) { return 2; }
        var ceiling = Task.Delay(TimeSpan.FromMilliseconds(ceilingMs));
        IDisposable? lease;
        try { lease = new FileKeepAwakeLock(args[0]).TryTake(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { lease = null; }
        // Another host took it between the asking host letting go and this taking it: no second Codex.
        if (lease is null) { return 3; }
        using (lease)
        {
            using var probe = new ProbeLauncher().Start(new ProbeCommand(args[2], args[3..], Environment.CurrentDirectory,
                new Dictionary<string, string?>(), Stdio: true));
            if (probe?.Input is not { } input || probe.Reader is not { } reader) { return 4; }
            using var host = Console.OpenStandardOutput();
            var relayed = RelayAsync(reader, host);
            var forwarded = ForwardAsync(Console.OpenStandardInput(), input);
            if (await Task.WhenAny(forwarded, probe.Exited) == forwarded && !await forwarded) { await Task.WhenAny(probe.Exited, ceiling); }
            probe.CloseInput();
            var code = await probe.Exited;
            // What Codex wrote last reaches the host, unless something it started still holds its output.
            await Task.WhenAny(relayed, Task.Delay(TimeSpan.FromSeconds(5)));
            return code;
        }
    }

    // True when the host closed it, false when the host went without.
    static async Task<bool> ForwardAsync(Stream from, Stream to)
    {
        var buffer = new byte[4096];
        var writable = true;
        try
        {
            int read;
            while ((read = await from.ReadAsync(buffer)) > 0)
            {
                var end = Array.IndexOf(buffer, Close, 0, read);
                var count = end < 0 ? read : end;
                if (writable && count > 0)
                {
                    try { await to.WriteAsync(buffer.AsMemory(0, count)); await to.FlushAsync(); }
                    catch (IOException) { writable = false; }
                }
                if (end >= 0) { return true; }
            }
        }
        catch (IOException) { }
        return false;
    }

    // Kept draining when the host is gone, so Codex never blocks on a full pipe.
    static async Task RelayAsync(Stream from, Stream to)
    {
        var buffer = new byte[4096];
        var writable = true;
        try
        {
            int read;
            while ((read = await from.ReadAsync(buffer)) > 0)
            {
                if (!writable) { continue; }
                try { await to.WriteAsync(buffer.AsMemory(0, read)); await to.FlushAsync(); }
                catch (IOException) { writable = false; }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }
}
