using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

// The cause of a planned restart (#1964): written by the host that is leaving, read once by the next one. Anything else
// (no marker, an old one, a damaged one) is not a cause: it stays "not recorded", never a guess.
public sealed class RestartMarkerTests : IDisposable
{
    static readonly DateTimeOffset Now = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
    readonly string folder = Path.Combine(Path.GetTempPath(), "abm-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose() { try { Directory.Delete(folder, recursive: true); } catch (IOException) { } }

    string Path_ => Path.Combine(folder, RestartMarker.FileName);

    [Theory]
    [InlineData(DiagnosticsRestartCause.App)]
    [InlineData(DiagnosticsRestartCause.Device)]
    [InlineData(DiagnosticsRestartCause.Watchdog)]
    public void A_written_cause_is_read_once_and_the_marker_is_gone(DiagnosticsRestartCause cause)
    {
        RestartMarker.Write(folder, cause, Now.AddSeconds(-5));

        Assert.Equal(cause, RestartMarker.Consume(folder, Now));
        Assert.False(File.Exists(Path_));
        Assert.Null(RestartMarker.Consume(folder, Now));
    }

    [Fact]
    public void No_marker_is_no_cause()
    {
        Assert.Null(RestartMarker.Consume(folder, Now));
    }

    [Fact]
    public void A_marker_older_than_ten_minutes_or_from_the_future_is_no_cause_and_is_removed()
    {
        RestartMarker.Write(folder, DiagnosticsRestartCause.App, Now.AddMinutes(-11));
        Assert.Null(RestartMarker.Consume(folder, Now));
        Assert.False(File.Exists(Path_));

        RestartMarker.Write(folder, DiagnosticsRestartCause.App, Now.AddMinutes(5));
        Assert.Null(RestartMarker.Consume(folder, Now));
        Assert.False(File.Exists(Path_));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"cause":"crash","at":"2026-11-24T11:59:55+00:00"}""")]
    [InlineData("""{"cause":"unknown","at":"2026-11-24T11:59:55+00:00"}""")]
    [InlineData("""{"cause":7,"at":"2026-11-24T11:59:55+00:00"}""")]
    [InlineData("""{"cause":"app"}""")]
    [InlineData("""[]""")]
    [InlineData("""{"cause":"\ud800","at":"2026-11-24T11:59:55+00:00"}""")]
    [InlineData("""{"cause":"app","at":"\ud800"}""")]
    public void A_damaged_or_unknown_marker_is_no_cause(string text)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path_, text);

        Assert.Null(RestartMarker.Consume(folder, Now));
        Assert.False(File.Exists(Path_));
    }

    [Fact]
    public void A_marker_that_cannot_be_written_never_stops_a_restart()
    {
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(Path_);

        RestartMarker.Write(folder, DiagnosticsRestartCause.App, Now);

        Assert.Null(RestartMarker.Consume(folder, Now));
    }

    [Fact]
    public void An_oversize_marker_is_not_read()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path_, """{"cause":"app","at":"2026-11-24T11:59:55+00:00","x":"%""".Replace("%", new string('a', 5000)) + "\"}");

        Assert.Null(RestartMarker.Consume(folder, Now));
        Assert.False(File.Exists(Path_));
    }

    [Fact]
    public void A_restart_nobody_gave_a_cause_for_writes_no_marker()
    {
        RestartMarker.Write(folder, null, Now);

        Assert.False(File.Exists(Path_));
    }

    // The updater, migrate and rollback send host.restart with nothing: only a client saying a person asked is named "app".
    [Theory]
    [Trait("Category", "Network")]
    [InlineData(null, "unnamed")]
    [InlineData("""{"asked":false}""", "unnamed")]
    [InlineData("""{"asked":"true"}""", "unnamed")]
    [InlineData("""{"asked":true}""", "asked")]
    public async Task Only_a_host_restart_that_says_a_person_asked_takes_the_asked_path(string? data, string path)
    {
        Directory.CreateDirectory(folder);
        var taken = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var control = new HostControl(new HostControlOptions
        {
            Profile = "test", Folder = folder, Version = "0.1.0", Machine = new MachineInfo("test", "Test", "windows", "0.1.0"),
            Running = new HostSettingsView(true),
            SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => throw new NotSupportedException(),
            Stop = () => throw new NotSupportedException(), Restart = () => taken.TrySetResult("unnamed"), RestartAsked = () => taken.TrySetResult("asked"),
        }, _ => { });
        await using var server = LocalServer.Start(LocalEndpoint.For(folder), LocalApi.Handler(null!, control, new AppCaller(), _ => { }));
        await using var ch = await LocalClient.ConnectAsync(LocalEndpoint.For(folder), TimeSpan.FromSeconds(10));
        using var body = data is null ? null : JsonDocument.Parse(data);

        await ch.CallAsync(HostOps.Restart, body?.RootElement);

        Assert.Equal(path, await taken.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // Program's top-level code cannot be run in a test without starting a host, so its wiring is read here.
    [Theory]
    [InlineData("() => { RestartMarker.Write(identity.Folder, restartCause, TimeProvider.System.GetUtcNow()); handingOver?.Invoke();")]
    [InlineData("DiagnosticsRestartCause? restartCause = null;")]
    [InlineData("void RestartHost(DiagnosticsRestartCause? cause = null)")]
    [InlineData("        restartCause = cause;")]
    [InlineData("() => RestartHost(DiagnosticsRestartCause.Watchdog)")]
    [InlineData("            RestartHost(DiagnosticsRestartCause.Device);")]
    [InlineData("        Restart = () => RestartHost(),")]
    [InlineData("        RestartAsked = () => RestartHost(DiagnosticsRestartCause.App),")]
    [InlineData("RestartMarker.Consume(identity.Folder, TimeProvider.System.GetUtcNow()));")]
    public void The_host_wires_the_marker_to_its_handover_its_requesters_and_diagnostics(string line)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }

        Assert.Contains(line, File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "Program.cs")));
    }

    sealed class AppCaller : ICallerGuard
    {
        public Caller Classify(IProtocolChannel channel, bool fresh = false) => new(CallerKind.App, "fixture");
    }
}
