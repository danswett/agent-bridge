using System.Collections.Concurrent;
using System.Text.Json;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #4104: every session.launch waited for Agency's session list (a command with a 20 s cap), new
// sessions included, and a scan that failed was read as "nothing to resume" for a minute. Fakes
// only: no relay, no agent and no Agency is started.
public sealed class LaunchScanTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;

    const string First = "44444444-4444-4444-8444-444444444444";
    const string Second = "55555555-5555-4555-8555-555555555555";

    // Agency as the catalog asks it: no profiles, and whatever the test has its session list say.
    sealed class Scans : ICommandRunner
    {
        public int Count;
        public volatile Func<Task<CommandResult>> Answer = TimedOut;

        public static Task<CommandResult> TimedOut() => Task.FromResult(new CommandResult(true, true, -1, ""));
        public static Task<CommandResult> Failed() => Task.FromResult(new CommandResult(true, false, 1, ""));

        public void Lists(params (string Id, string Folder)[] sessions)
        {
            var output = JsonSerializer.Serialize(new { sessions = sessions.Select(s => new { session_id = s.Id, can_resume = true, summary = "Ship it", folder = s.Folder }) });
            Answer = () => Task.FromResult(new CommandResult(true, false, 0, output));
        }

        public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            if (arguments[0] == "config") { return Task.FromResult(new CommandResult(true, false, 0, "No profiles configured.\n")); }
            Interlocked.Increment(ref Count);
            return Answer();
        }
    }

    LaunchService Service(AgencyCatalog catalog, ConcurrentQueue<string?>? folderChecks = null)
    {
        locator.Installed["agency"] = @"C:\fake\agency.exe";
        return new(source, probe, screens, starter, locator, catalog, new LaunchServiceOptions
        {
            CopilotHome = f.CopilotHome,
            ClaudeHome = f.ClaudeHome,
            CodexHome = f.CodexHome,
            Config = Config(),
            PlatformSupported = true,
            IsSystemDirectory = _ => false,
            RegistrationWait = Patience,
            PollInterval = TimeSpan.FromMilliseconds(25),
            ScreenAfter = TimeSpan.Zero,
            ScreenEvery = TimeSpan.Zero,
            BeforeFolderCheck = (folder, _) => folderChecks?.Enqueue(folder),
        });
    }

    static LaunchRequest New() => new() { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Workspace = "App", Prompt = "go" };
    static LaunchRequest Resume(string id) => new() { Request = Guid.NewGuid().ToString("D"), Resume = id };

    // The host holds a list as it does in life: from a background scan that worked.
    static async Task HoldAsync(AgencyCatalog catalog)
    {
        await WaitAsync(() => Task.FromResult(catalog.CachedSessions(@"C:\fake\agency.exe").Ready));
    }

    [Fact]
    public async Task A_new_launch_asks_for_no_session_list_checks_no_resume_folder_and_starts_while_a_scan_hangs()
    {
        Resumable(First, app, "Old work");
        var hung = new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var agency = new Scans { Answer = () => hung.Task };
        var folderChecks = new ConcurrentQueue<string?>();
        var service = Service(new AgencyCatalog(agency), folderChecks);
        try
        {
            var result = await service.LaunchAsync(New(), "phone").WaitAsync(Patience);

            Assert.Equal(LaunchOutcome.Started, result.Outcome);
            Assert.Equal(0, agency.Count);
            Assert.Empty(folderChecks);
        }
        finally { hung.TrySetResult(await Scans.TimedOut()); }
    }

    [Fact]
    public async Task A_resume_after_a_scan_times_out_still_finds_the_session_the_held_list_has()
    {
        var agency = new Scans();
        agency.Lists((First, app));
        var catalog = new AgencyCatalog(agency);
        var service = Service(catalog);
        await HoldAsync(catalog);
        agency.Answer = Scans.TimedOut;

        var result = await service.LaunchAsync(Resume(First), "phone").WaitAsync(Patience);

        Assert.Equal((LaunchOutcome.Started, First), (result.Outcome, result.Session));
        Assert.Equal(2, agency.Count);
    }

    [Fact]
    public async Task A_scan_that_failed_with_nothing_held_does_not_refuse_the_next_resume_for_a_minute()
    {
        var agency = new Scans();
        var service = Service(new AgencyCatalog(agency));
        Assert.Equal(LaunchOutcome.Refused, (await service.LaunchAsync(Resume(First), "phone").WaitAsync(Patience)).Outcome);

        agency.Lists((First, app));
        var next = await service.LaunchAsync(Resume(First), "phone").WaitAsync(Patience);

        Assert.Equal((LaunchOutcome.Started, First), (next.Outcome, next.Session));
    }

    [Fact]
    public async Task A_held_list_never_offers_a_session_that_is_live_or_still_starting()
    {
        var agency = new Scans();
        agency.Lists((First, app), (Second, app));
        var catalog = new AgencyCatalog(agency);
        var service = Service(catalog);
        await HoldAsync(catalog);
        agency.Answer = Scans.TimedOut;
        Assert.NotNull((await service.TransferableAsync(First)).Entry);

        // First is seen running at the machine; Second is started here and has yet to register.
        Live(First, 777);
        starter.Registers = false;
        var starting = service.LaunchAsync(Resume(Second), "phone");
        await WaitAsync(() => Task.FromResult(service.Running(Second)));

        foreach (var id in new[] { First, Second })
        {
            var offered = await service.TransferableAsync(id);
            Assert.Null(offered.Entry);
            Assert.StartsWith("that session is running on its machine", offered.Problem);
        }
        Assert.Equal("that session is already running; two agents on one session would corrupt it", (await service.LaunchAsync(Resume(First), "phone").WaitAsync(Patience)).Reason);
        Assert.Single(starter.Specs);
        starter.Register(starter.Specs[0]);
        await starting.WaitAsync(Patience * 3);
    }

    [Fact]
    public async Task A_failed_scan_answers_with_the_last_good_list_and_with_nothing_only_if_none_ever_worked()
    {
        var time = new FakeTimeProvider();
        var agency = new Scans { Answer = Scans.Failed };
        var catalog = new AgencyCatalog(agency, time);
        Assert.Empty(await catalog.SessionsAsync("agency"));
        Assert.Empty(await catalog.SessionsAsync("agency"));
        // Nothing known is not kept: each ask scans again.
        Assert.Equal(2, agency.Count);

        agency.Lists((First, app));
        Assert.Equal(First, Assert.Single(await catalog.SessionsAsync("agency")).Id);
        foreach (var failure in new Func<Task<CommandResult>>[] { Scans.TimedOut, Scans.Failed })
        {
            agency.Answer = failure;
            time.Advance(TimeSpan.FromSeconds(61));
            Assert.Equal(First, Assert.Single(await catalog.SessionsAsync("agency")).Id);
            // Kept for the minute, so the next launch does not wait on a scan again.
            Assert.Equal(First, Assert.Single(await catalog.SessionsAsync("agency")).Id);
        }
        Assert.Equal(5, agency.Count);
        // Another Agency's list is never answered for this one.
        Assert.Empty(await catalog.SessionsAsync("another"));

        // A scan that works and finds nothing replaces the list.
        agency.Lists();
        time.Advance(TimeSpan.FromSeconds(61));
        Assert.Empty(await catalog.SessionsAsync("agency"));
        agency.Answer = Scans.Failed;
        time.Advance(TimeSpan.FromSeconds(61));
        Assert.Empty(await catalog.SessionsAsync("agency"));
    }
}
