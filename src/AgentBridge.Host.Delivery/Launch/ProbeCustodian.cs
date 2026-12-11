using System.Globalization;
using AgentBridge.Host.Core.DevBox;
using AgentBridge.Host.Core.Usage;

namespace AgentBridge.Host.Delivery.Launch;

// Host-internal `--probe-custodian <lease file> <ceiling ms> <program> <arguments...>` (#6729).
// The copied runtime holds both leases until the agent exits; Codex keeps input until close or ceiling, never killed mid-refresh.
internal static class ProbeCustodian
{
    // Never in Codex's UTF-8 input: the host's own close, as against the end of a host that went.
    public const byte Close = 0xFF;

    public static Task<int> RunAsync(string[] args) => RunAsync(args, new ProbeLauncher().Start,
        Console.OpenStandardInput(), Console.OpenStandardOutput(), TimeProvider.System,
        () => File.Open(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory) + ".lease",
            FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read | FileShare.Delete));

    internal static async Task<int> RunAsync(string[] args, Func<ProbeCommand, IProbeProcess?> start,
        Stream hostInput, Stream hostOutput, TimeProvider clock, Func<IDisposable> acquireRuntime)
    {
        if (args.Length < 3 || !long.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ceilingMs)) { return 2; }
        var ceiling = Task.Delay(TimeSpan.FromMilliseconds(ceilingMs), clock);
        IDisposable? lease;
        try { lease = new FileKeepAwakeLock(args[0]).TryTake(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { lease = null; }
        // Another host took it between the asking host letting go and this taking it: no second Codex.
        if (lease is null) { return 3; }
        using (lease)
        {
            IDisposable runtime;
            try { runtime = acquireRuntime(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { Console.Error.WriteLine("probe runtime lease unavailable"); return 4; }
            using var runtimeHold = runtime;
            var collect = args[2] == "--collect";
            if (collect && args.Length < 4) { return 2; }
            var program = collect ? 3 : 2;
            using var probe = start(new ProbeCommand(args[program], args[(program + 1)..], Environment.CurrentDirectory,
                new Dictionary<string, string?>(), Stdio: !collect));
            if (collect)
            {
                if (probe is null) { return 4; }
                var exit = await probe.Exited;
                try { await hostOutput.WriteAsync(System.Text.Encoding.UTF8.GetBytes(await probe.Output)); }
                catch (IOException) { /* The host may have gone; the probe still finished with its lease held. */ }
                return exit;
            }
            if (probe?.Input is not { } input || probe.Reader is not { } reader) { return 4; }
            using var host = hostOutput;
            var relayed = RelayAsync(reader, host);
            var forwarded = ForwardAsync(hostInput, input);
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
