using System.Collections.Concurrent;
using System.Text.Json;
using AgentBridge.Host.Core.Restore;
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

    const string AgencyExe = @"C:\fake\agency.exe";

    LaunchService Service(AgencyCatalog catalog, ConcurrentQueue<string?>? folderChecks = null, LaunchConfig? config = null)
    {
        locator.Installed["agency"] = AgencyExe;
        return new(source, probe, screens, starter, locator, catalog, new LaunchServiceOptions
        {
            CopilotHome = f.CopilotHome,
            ClaudeHome = f.ClaudeHome,
            CodexHome = f.CodexHome,
            Config = config ?? Config(),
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
        await WaitAsync(() => Task.FromResult(catalog.CachedSessions(AgencyExe).Ready));
    }

    [Fact]
    public async Task A_new_launch_asks_Agency_for_no_session_list_and_checks_no_resume_folder()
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_background_scan_inside_the_minute_is_what_launch_options_and_a_resume_both_answer_with(bool resumeScanWorked)
    {
        var agency = new Scans();
        agency.Lists((First, app));
        var time = new FakeTimeProvider();
        var catalog = new AgencyCatalog(agency, time);
        var service = Service(catalog);
        await HoldAsync(catalog);
        // The scan a resume waits for starts the minute, whether it fails or works.
        if (!resumeScanWorked) { agency.Answer = Scans.TimedOut; }
        Assert.NotNull((await service.TransferableAsync(First)).Entry);

        agency.Lists((Second, app));
        catalog.Refresh(AgencyExe);
        // A background scan waits out the gap after the last one; a second at a time keeps the resumes below inside the minute.
        await WaitAsync(() => { time.Advance(TimeSpan.FromSeconds(1)); return Task.FromResult(catalog.CachedSessions(AgencyExe).Entries is [{ Id: Second }]); });

        Assert.Equal([Second], (await service.OptionsAsync()).Resumable.Select(r => r.Id));
        Assert.StartsWith("No resumable session", (await service.LaunchAsync(Resume(First), "phone").WaitAsync(Patience)).Reason);
        Assert.Equal(LaunchOutcome.Started, (await service.LaunchAsync(Resume(Second), "phone").WaitAsync(Patience)).Outcome);
        // Neither resume scanned again inside the minute.
        Assert.Equal(3, agency.Count);
    }

    // #7471: Agency is asked only for its newest, by its own updated_at, which can stay at a long session's start.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_cut_Agency_list_is_topped_up_from_Copilots_store_under_Agency(bool cut)
    {
        const string Empty = "66666666-6666-4666-8666-666666666666", Refused = "77777777-7777-4777-8777-777777777777";
        foreach (var (id, transcript) in new[] { (First, "{}\n"), (Empty, ""), (Refused, "{}\n") })
        {
            Resumable(id, app, "Stored " + id[..4]);
            File.WriteAllText(Path.Combine(f.CopilotHome, "session-state", id, "events.jsonl"), transcript);
        }
        var output = JsonSerializer.Serialize(new
        {
            sessions = new[]
            {
                new { session_id = Second, can_resume = true, summary = "Listed", folder = app },
                new { session_id = Refused, can_resume = false, summary = "Refused", folder = app },
            },
            next_cursor = cut ? "more" : null,
        });
        var agency = new Scans { Answer = () => Task.FromResult(new CommandResult(true, false, 0, output)) };
        var catalog = new AgencyCatalog(agency);
        var service = Service(catalog);
        await catalog.SessionsAsync(AgencyExe);

        var offered = (await service.OptionsAsync()).Resumable;

        Assert.Contains(offered, r => r.Id == Second && r.Launcher == "agency");
        Assert.Equal(cut, offered.Any(r => r.Id == First && r.Launcher == "agency"));
        Assert.Equal(cut ? 2 : 1, offered.Count);
    }

    // A page of only refused sessions is still cut, and a session past both lists is still Agency's to resume.
    [Fact]
    public async Task Past_a_cut_Agency_list_an_old_session_found_by_its_id_resumes_under_Agency()
    {
        const string Old = "88888888-8888-4888-8888-888888888888";
        var now = DateTime.UtcNow;
        void Stored(string id, string summary, DateTime at, bool transcript)
        {
            Resumable(id, app, summary);
            var dir = Path.Combine(f.CopilotHome, "session-state", id);
            if (transcript) { File.WriteAllText(Path.Combine(dir, "events.jsonl"), "{}\n"); File.SetLastWriteTimeUtc(Path.Combine(dir, "events.jsonl"), at); }
            Directory.SetLastWriteTimeUtc(dir, at);
        }
        Stored(First, "Recent", now, true);
        Stored(Old, "Long ago", now.AddYears(-1), true);
        for (var i = 0; i < ResumableStore.ScanLimit; i++) { Stored($"{i:x8}-0000-4000-8000-000000000000", "Filler", now.AddDays(-1), false); }
        var output = JsonSerializer.Serialize(new
        {
            sessions = new[] { new { session_id = Second, can_resume = false, summary = "Refused", folder = app } },
            next_cursor = "more",
        });
        var agency = new Scans { Answer = () => Task.FromResult(new CommandResult(true, false, 0, output)) };
        var catalog = new AgencyCatalog(agency);
        var service = Service(catalog);
        await catalog.SessionsAsync(AgencyExe);

        var offered = (await service.OptionsAsync()).Resumable;
        var listed = Assert.Single(offered, r => r.Id is First or Second or Old);
        Assert.Equal((First, "agency"), (listed.Id, listed.Launcher));
        starter.AfterStart = _ => Resumable(Old, app, "Long ago");

        var result = await service.LaunchAsync(Resume(Old), "phone").WaitAsync(Patience);

        Assert.Equal((LaunchOutcome.Started, Old), (result.Outcome, result.Session));
        Assert.Equal(AgencyExe, Assert.Single(starter.Specs).Executable);
    }

    [Fact]
    public async Task A_restore_with_no_scan_that_ever_worked_waits_for_one_scan_not_two()
    {
        Resumable(First, app, "Newer", DateTimeOffset.UtcNow.AddHours(-1));
        Resumable(Second, app, "Older", DateTimeOffset.UtcNow.AddHours(-2));
        var hung = new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var agency = new Scans();
        agency.Answer = () => agency.Count == 1 ? Scans.TimedOut() : hung.Task;
        // One resume offered, so the older session is looked up by its id after the list.
        var service = Service(new AgencyCatalog(agency), config: Config(c => c with { ResumeCount = 1 }));
        try
        {
            var result = await service.ResumeAsync(new ResumeAsk(Second, AgentKind.Copilot, null, "restore")).WaitAsync(Patience);

            Assert.Equal((LaunchOutcome.Started, Second), (result.Outcome, result.Session));
        }
        finally { hung.TrySetResult(await Scans.TimedOut()); }
    }

    [Fact]
    public async Task A_restore_with_resume_lists_off_still_waits_for_the_scan_that_knows_its_session()
    {
        var agency = new Scans();
        agency.Lists((First, app));
        var service = Service(new AgencyCatalog(agency), config: Config(c => c with { ResumeCount = 0 }));

        var result = await service.ResumeAsync(new ResumeAsk(First, AgentKind.Copilot, null, "restore")).WaitAsync(Patience);

        Assert.Equal((LaunchOutcome.Started, First), (result.Outcome, result.Session));
        Assert.Equal(1, agency.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Agency_sessions_are_ranked_by_the_later_of_catalog_time_and_current_transcript_activity(bool missingCatalogTime)
    {
        var now = DateTimeOffset.UtcNow;
        Resumable(First, app, "Long running");
        Resumable(Second, app, "Short session");
        var firstEvents = Path.Combine(f.CopilotHome, "session-state", First, "events.jsonl");
        var secondEvents = Path.Combine(f.CopilotHome, "session-state", Second, "events.jsonl");
        File.WriteAllText(firstEvents, "");
        File.WriteAllText(secondEvents, "");
        File.SetLastWriteTimeUtc(firstEvents, now.AddHours(-4).UtcDateTime);
        File.SetLastWriteTimeUtc(secondEvents, now.AddHours(-5).UtcDateTime);
        var output = JsonSerializer.Serialize(new
        {
            sessions = new[]
            {
                new { session_id = First, can_resume = true, summary = "Long running", folder = app, updated_at = missingCatalogTime ? null : (DateTimeOffset?)now.AddHours(-3) },
                new { session_id = Second, can_resume = true, summary = "Short session", folder = app, updated_at = (DateTimeOffset?)now.AddHours(-1) },
            },
        });
        var agency = new Scans { Answer = () => Task.FromResult(new CommandResult(true, false, 0, output)) };
        var catalog = new AgencyCatalog(agency);
        var service = Service(catalog, config: Config(c => c with { ResumeCount = 1 }));
        await catalog.SessionsAsync(AgencyExe);

        Assert.Equal(Second, Assert.Single((await service.OptionsAsync()).Resumable).Id);
        File.SetLastWriteTimeUtc(firstEvents, now.UtcDateTime);
        Assert.Equal(First, Assert.Single((await service.OptionsAsync()).Resumable).Id);
        Assert.Equal(1, agency.Count);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public async Task A_person_can_resume_a_stored_session_outside_the_picker_but_not_while_it_is_running(int resumeCount, bool agencyKnowsIt)
    {
        Resumable(First, app, "Long ago", DateTimeOffset.UtcNow.AddYears(-1));
        Resumable(Second, app, "Newer", DateTimeOffset.UtcNow);
        var agency = new Scans();
        if (agencyKnowsIt) { agency.Lists((Second, app), (First, app)); }
        else { agency.Lists(); }
        var catalog = new AgencyCatalog(agency);
        var service = Service(catalog, config: Config(c => c with { ResumeCount = resumeCount }));
        await catalog.SessionsAsync(AgencyExe);
        Assert.DoesNotContain((await service.OptionsAsync()).Resumable, e => e.Id == First);
        starter.AfterStart = _ => Resumable(First, app, "Long ago");

        var result = await service.LaunchAsync(Resume(First), "phone").WaitAsync(Patience);

        Assert.Equal((LaunchOutcome.Started, First), (result.Outcome, result.Session));
        var started = Assert.Single(starter.Specs);
        Assert.Equal(app, started.WorkingDirectory);
        Assert.Contains(First, started.Arguments);
        var again = await service.LaunchAsync(Resume(First), "phone").WaitAsync(Patience);
        Assert.Equal(LaunchOutcome.Refused, again.Outcome);
        Assert.Equal("that session is already running; two agents on one session would corrupt it", again.Reason);
        Assert.Single(starter.Specs);
    }

    [Fact]
    public async Task A_persons_by_id_resume_still_requires_a_stored_session_in_an_approved_folder()
    {
        Resumable(First, elsewhere, "Not approved");
        var service = Launcher(Config(c => c with { ResumeCount = 0 }));

        var unapproved = await service.LaunchAsync(Resume(First), "phone").WaitAsync(Patience);
        var missing = await service.LaunchAsync(Resume(Second), "phone").WaitAsync(Patience);

        Assert.Equal(LaunchOutcome.Refused, unapproved.Outcome);
        Assert.Equal("Resume refused: the original directory must exist and be an approved workspace.", unapproved.Reason);
        Assert.Equal(LaunchOutcome.Refused, missing.Outcome);
        Assert.StartsWith("No resumable session", missing.Reason);
        Assert.Empty(starter.Specs);
    }

    [Fact]
    public async Task A_by_id_resume_does_not_replace_a_persons_unoffered_model_with_a_default()
    {
        Resumable(First, app, "Old work");
        var service = Launcher(Config(c => c with { ResumeCount = 0 }));

        var result = await service.LaunchAsync(Resume(First) with { Model = "not-offered" }, "phone").WaitAsync(Patience);

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.StartsWith("model not offered", result.Reason);
        Assert.Empty(starter.Specs);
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
