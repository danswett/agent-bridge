using System.Diagnostics;
using System.Globalization;
using System.Text;
using AgentBridge.Host;
using AgentBridge.Host.Core.DevBox;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Tests;
using AgentBridge.Transport.Tests;
using Xunit;

// A standalone Codex probe's custodian (#6729), across real process boundaries: the host's own
// executable as custodian, and this assembly as a fake app-server that echoes its input and records
// when that input ended. No Codex, sign-in or serving host is started. The fake exits only when told,
// so its still running is never inferred from time.
[Trait("Category", "Process")]
public sealed class ProbeCustodianTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("abcustody-").FullName;

    string Lease => Path.Combine(root, "codex.lock");
    string State => Path.Combine(root, "state");

    static string Dotnet => Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
    static string Tests => typeof(AgentBridge.Host.Tests.Program).Assembly.Location;

    // The real host's entry point, as the copied runtime's executable runs it.
    static ProbeLauncher Launcher() => new(() => (Dotnet, [typeof(HostSettings).Assembly.Location], null));

    // The command's environment is the custodian's too, so the real host it starts gets this test's
    // own profile root (#4520), never the machine's.
    static ProbeCommand Command(string state, IDisposable handed, string lease, TimeSpan ceiling) =>
        new(Dotnet, [Tests, "fake-app-server", state], Path.GetDirectoryName(state)!,
            new Dictionary<string, string?> { [HostProcessIsolation.RootVariable] = Path.GetDirectoryName(state)! }, Stdio: true,
            new ProbeCustody(lease, handed, ceiling));

    public void Dispose()
    {
        // Lets any fake still waiting go.
        File.WriteAllText(State + ".exit", "");
        try { Directory.Delete(root, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    [WindowsFact("probes are taken into custody only on Windows")]
    public async Task When_the_host_exits_Codex_keeps_its_input_and_lease_until_the_ceiling()
    {
        var start = new ProcessStartInfo(Dotnet) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { Tests, "probe-owner-child", Lease, State, "30000" }) { start.ArgumentList.Add(a); }
        HostProcessIsolation.Isolate(start, root);
        var clock = Stopwatch.StartNew();
        using (var owner = Process.Start(start)!)
        {
            await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
            Assert.Equal(0, owner.ExitCode);
        }
        await Task.Delay(500);
        // The ceiling runs from the custodian's start, so a start this slow could not tell.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(25), "the host took too long to start its probe");
        Assert.DoesNotContain("eof", Read());
        Assert.True(Held(), "the lease went with the host while Codex still ran");

        // Not killed: its input ends at the ceiling, and the lease is kept while it finishes.
        await Until(() => Read().Contains("eof", StringComparison.Ordinal));
        Assert.True(Held());
        File.WriteAllText(State + ".exit", "");
        await Until(() => !Held());
    }

    [WindowsFact("probes are taken into custody only on Windows")]
    public async Task The_hosts_own_close_ends_Codex_input_at_once_and_the_lease_goes_only_with_Codex()
    {
        using var probe = Launcher().Start(Command(State, new FileKeepAwakeLock(Lease).TryTake()!, Lease, TimeSpan.FromMinutes(10)))!;
        Assert.Equal("ping", await PingAsync(probe));

        probe.CloseInput();
        await Until(() => Read().Contains("eof", StringComparison.Ordinal));
        Assert.True(Held());
        Assert.False(probe.Exited.IsCompleted);

        File.WriteAllText(State + ".exit", "");
        Assert.Equal(0, await probe.Exited.WaitAsync(TimeSpan.FromMinutes(1)));
        Assert.False(Held());
    }

    [WindowsFact("probes are taken into custody only on Windows")]
    public async Task A_custodian_that_cannot_take_the_lease_over_starts_nothing()
    {
        // Another host's, taken between this one letting go and the custodian taking it.
        using var other = new FileKeepAwakeLock(Lease).TryTake()!;
        using var probe = Launcher().Start(Command(State, new MemoryStream(), Lease, TimeSpan.FromMinutes(10)))!;
        Assert.NotEqual(0, await probe.Exited.WaitAsync(TimeSpan.FromMinutes(1)));
        Assert.False(File.Exists(State));
    }

    // Starts the probe in custody, sees it answer, and exits holding its pipes, as an updated host does.
    public static int OwnerChild(string lease, string state, string ceiling)
    {
        var probe = Launcher().Start(Command(state, new FileKeepAwakeLock(lease).TryTake()!, lease,
            TimeSpan.FromMilliseconds(int.Parse(ceiling, CultureInfo.InvariantCulture))));
        return probe is not null && PingAsync(probe).GetAwaiter().GetResult() == "ping" ? 0 : 1;
    }

    public static int FakeAppServer(string state)
    {
        Note(state, "started");
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        var buffer = new byte[256];
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            try { output.Write(buffer, 0, read); output.Flush(); }
            catch (IOException) { }
        }
        Note(state, "eof");
        for (var i = 0; i < 2400 && !File.Exists(state + ".exit"); i++) { Thread.Sleep(50); }
        return 0;
    }

    // The test reads the file while this writes it.
    static void Note(string state, string what)
    {
        for (var i = 0; ; i++)
        {
            try { File.AppendAllText(state, what + "\n"); return; }
            catch (IOException) when (i < 200) { Thread.Sleep(10); }
        }
    }

    static async Task<string?> PingAsync(IProbeProcess probe)
    {
        await probe.Input!.WriteAsync("ping\n"u8.ToArray());
        await probe.Input.FlushAsync();
        return await new StreamReader(probe.Reader!, Encoding.UTF8).ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(1));
    }

    string Read()
    {
        try { return File.Exists(State) ? File.ReadAllText(State) : ""; }
        catch (IOException) { return ""; }
    }

    bool Held()
    {
        using var lease = new FileKeepAwakeLock(Lease).TryTake();
        return lease is null;
    }

    static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddMinutes(1);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            await Task.Delay(50);
        }
    }
}
