using System.Collections.Concurrent;
using AgentBridge.Host.Core.Restore;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

// #4104: every session.launch waited for Agency's session list (a command with a 20 s cap), new
// sessions included. #7526: no listing or resume asks Agency for its list at all; Copilot's own
// store is listed under Agency. Fakes only: no relay, no agent and no Agency is started.
public sealed class LaunchScanTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;

    const string First = "44444444-4444-4444-8444-444444444444";
    const string Second = "55555555-5555-4555-8555-555555555555";

    // Agency as the catalog asks it: no profiles; any other ask (a session list) is counted and times out.
    sealed class Scans : ICommandRunner
    {
        public int Count;
        public volatile Func<Task<CommandResult>> Answer = TimedOut;

        public static Task<CommandResult> TimedOut() => Task.FromResult(new CommandResult(true, true, -1, ""));

        public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            if (arguments[0] == "config") { return Task.FromResult(new CommandResult(true, false, 0, "No profiles configured.\n")); }
            Interlocked.Increment(ref Count);
            return Answer();
        }
    }

    const string AgencyExe = @"C:\fake\agency.exe";

    LaunchService Service(Scans agency, ConcurrentQueue<string?>? folderChecks = null, LaunchConfig? config = null, Action? onFolderCheck = null, bool agencyInstalled = true)
    {
        if (agencyInstalled) { locator.Installed["agency"] = AgencyExe; }
        return new(source, probe, screens, starter, locator, new AgencyCatalog(agency), new LaunchServiceOptions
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
            BeforeFolderCheck = (folder, _) => { folderChecks?.Enqueue(folder); onFolderCheck?.Invoke(); },
        });
    }

    static LaunchRequest New() => new() { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Workspace = "App", Prompt = "go" };
    static LaunchRequest Resume(string id) => new() { Request = Guid.NewGuid().ToString("D"), Resume = id };

    // A Copilot session in its store, last used at `at`; transcript null for none.
    void Stored(string id, string summary, DateTime at, string? transcript = "{}\n")
    {
        Resumable(id, app, summary);
        var dir = Path.Combine(f.CopilotHome, "session-state", id);
        if (transcript is not null)
        {
            var events = Path.Combine(dir, "events.jsonl");
            File.WriteAllText(events, transcript);
            File.SetLastWriteTimeUtc(events, at);
        }
        Directory.SetLastWriteTimeUtc(dir, at);
    }

    [Fact]
    public async Task A_new_launch_asks_Agency_for_no_session_list_and_checks_no_resume_folder()
    {
        Resumable(First, app, "Old work");
        var agency = new Scans();
        var folderChecks = new ConcurrentQueue<string?>();
        var service = Service(agency, folderChecks);

        var result = await service.LaunchAsync(New(), "phone").WaitAsync(Patience);

        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.Equal(0, agency.Count);
        Assert.Empty(folderChecks);
    }

    [Fact]
    public async Task Launch_options_and_a_resume_under_Agency_ask_Agency_for_no_session_list()
    {
        Stored(First, "Old work", DateTime.UtcNow);
        var agency = new Scans();
        var service = Service(agency);

        var options = await service.OptionsAsync();
        var listed = Assert.Single(options.Resumable);
        var handed = await service.TransferableAsync(First);
        var result = await service.LaunchAsync(Resume(First), "phone").WaitAsync(Patience);

        Assert.Equal((First, "agency"), (listed.Id, listed.Launcher));
        Assert.Null(options.ResumablePending);
        Assert.Equal(First, handed.Entry?.Id);
        Assert.Equal((LaunchOutcome.Started, First), (result.Outcome, result.Session));
        Assert.Equal(AgencyExe, Assert.Single(starter.Specs).Executable);
        Assert.Equal(0, agency.Count);
    }

    // #6719: the session scan is gone, not just unused, so no launch path can start asking Agency for its list again. The launch
    // tests above prove through the Scans spy that no ask is made; this pins that the removed list API (#7526) stays removed.
    [Fact]
    public void Agency_holds_no_session_list_api()
    {
        const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly;
        var methods = typeof(AgencyCatalog).GetMethods(Any);
        Assert.DoesNotContain(methods, m => m.Name is "SessionsAsync" or "CachedSessions" or "Refresh" or "ScanAsync" or "ParseSessions");
        // Internal and private helpers count too, so a list cannot come back behind another name.
        Assert.DoesNotContain(methods, m => m.ReturnType.ToString().Contains(nameof(ResumeEntry), StringComparison.Ordinal));
    }

    // Agency lists no session with no conversation, so none is offered under it; Copilot alone keeps offering them.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Copilots_store_is_listed_newest_by_transcript_and_under_Agency_without_sessions_that_hold_no_conversation(bool agencyInstalled)
    {
        const string Empty = "66666666-6666-4666-8666-666666666666", Missing = "77777777-7777-4777-8777-777777777777";
        var now = DateTime.UtcNow;
        Stored(First, "Older", now.AddHours(-3));
        Stored(Second, "Newer", now.AddHours(-2));
        Stored(Empty, "Empty", now.AddHours(-1), "");
        Stored(Missing, "Missing", now, null);
        var service = Service(new Scans(), agencyInstalled: agencyInstalled);

        var offered = (await service.OptionsAsync()).Resumable.Select(r => (r.Id, r.Launcher));

        Assert.Equal(agencyInstalled ? [(Second, "agency"), (First, "agency")] : [(Missing, "copilot"), (Empty, "copilot"), (Second, "copilot"), (First, "copilot")], offered);
    }

    [Fact]
    public async Task A_stored_session_that_is_live_or_still_starting_is_never_offered()
    {
        var now = DateTime.UtcNow;
        Stored(First, "First", now);
        Stored(Second, "Second", now.AddMinutes(-1));
        var service = Service(new Scans());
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
    public async Task A_session_found_running_while_the_options_are_gathered_is_not_offered_for_resume()
    {
        const string Id = "99999999-9999-4999-8999-999999999999";
        Stored(Id, "Ship it", DateTime.UtcNow);
        var service = Service(new Scans(), onFolderCheck: () =>
        {
            File.WriteAllText(Path.Combine(f.CopilotHome, "session-state", Id, "inuse.950.lock"), "");
            f.Processes.Run(AgentKind.Copilot, 950, "copilot", DateTimeOffset.UtcNow);
            source.RefreshAsync().GetAwaiter().GetResult();
        });

        var options = await service.OptionsAsync();

        Assert.Equal(Id, Assert.Single(source.Snapshot()).Id);
        Assert.DoesNotContain(options.Resumable, r => r.Id == Id);
    }

    // Past the store's newest, an old session asked for by its id is still Agency's to resume.
    [Fact]
    public async Task Past_the_listed_sessions_an_old_session_found_by_its_id_resumes_under_Agency()
    {
        const string Old = "88888888-8888-4888-8888-888888888888";
        var now = DateTime.UtcNow;
        Stored(First, "Recent", now);
        Stored(Old, "Long ago", now.AddYears(-1));
        for (var i = 0; i < ResumableStore.ScanLimit; i++) { Stored($"{i:x8}-0000-4000-8000-000000000000", "Filler", now.AddDays(-1), null); }
        var service = Service(new Scans());

        var listed = Assert.Single((await service.OptionsAsync()).Resumable, r => r.Id is First or Old);
        Assert.Equal((First, "agency"), (listed.Id, listed.Launcher));
        starter.AfterStart = _ => Resumable(Old, app, "Long ago");

        var result = await service.LaunchAsync(Resume(Old), "phone").WaitAsync(Patience);

        Assert.Equal((LaunchOutcome.Started, Old), (result.Outcome, result.Session));
        Assert.Equal(AgencyExe, Assert.Single(starter.Specs).Executable);
    }

    [Fact]
    public async Task A_restore_with_resume_lists_off_finds_its_session_without_an_Agency_scan()
    {
        Stored(First, "Old work", DateTime.UtcNow);
        var agency = new Scans();
        var service = Service(agency, config: Config(c => c with { ResumeCount = 0 }));

        var result = await service.ResumeAsync(new ResumeAsk(First, AgentKind.Copilot, null, "restore")).WaitAsync(Patience);

        Assert.Equal((LaunchOutcome.Started, First), (result.Outcome, result.Session));
        Assert.Equal(0, agency.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_person_can_resume_a_stored_session_outside_the_picker_but_not_while_it_is_running(int resumeCount)
    {
        Stored(First, "Long ago", DateTime.UtcNow.AddYears(-1));
        Stored(Second, "Newer", DateTime.UtcNow);
        var service = Service(new Scans(), config: Config(c => c with { ResumeCount = resumeCount }));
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

    // #6230: resumable retention moves old sessions to session-state-archive; resuming one brings it back.
    string Archive(string id)
    {
        var archived = Path.Combine(f.CopilotHome, "session-state-archive", id);
        Directory.CreateDirectory(Path.GetDirectoryName(archived)!);
        Directory.Move(Path.Combine(f.CopilotHome, "session-state", id), archived);
        return archived;
    }

    // An Agency-only host resumes Copilot's sessions too, so it restores them as well.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resuming_an_archived_session_restores_it_and_resumes_it(bool agencyOnly)
    {
        Stored(First, "Old work", DateTime.UtcNow.AddDays(-30));
        var archived = Archive(First);
        if (agencyOnly) { locator.Installed.Remove("copilot"); }
        var service = Service(new Scans(), agencyInstalled: agencyOnly);

        var result = await service.LaunchAsync(Resume(First), "phone").WaitAsync(Patience);

        Assert.Equal((LaunchOutcome.Started, First), (result.Outcome, result.Session));
        Assert.True(Directory.Exists(Path.Combine(f.CopilotHome, "session-state", First)));
        Assert.False(Directory.Exists(archived));
    }

    // #8176 read: a pass still running archived it after the list was read and before the resume's hold, so its entry is still listed.
    [Fact]
    public async Task A_warm_listed_resume_archived_by_an_unfinished_pass_is_restored_before_it_starts()
    {
        Stored(First, "Old work", DateTime.UtcNow.AddDays(-30));
        var service = Service(new Scans(), agencyInstalled: false);
        Assert.Contains((await service.OptionsAsync()).Resumable, e => e.Id == First);
        var archived = Archive(First);

        var result = await service.LaunchAsync(Resume(First), "phone").WaitAsync(Patience);

        Assert.Equal((LaunchOutcome.Started, First), (result.Outcome, result.Session));
        Assert.True(Directory.Exists(Path.Combine(f.CopilotHome, "session-state", First)));
        Assert.False(Directory.Exists(archived));
    }

    // #8176 read: a warm listed entry whose folder cannot be moved back (a file in its place) must not start without it.
    [Fact]
    public async Task A_warm_listed_resume_that_cannot_be_restored_is_refused()
    {
        Stored(First, "Old work", DateTime.UtcNow.AddDays(-30));
        var service = Service(new Scans(), agencyInstalled: false);
        Assert.Contains((await service.OptionsAsync()).Resumable, e => e.Id == First);
        var archived = Archive(First);
        File.WriteAllText(Path.Combine(f.CopilotHome, "session-state", First), "blocks the move");

        var result = await service.LaunchAsync(Resume(First), "phone").WaitAsync(Patience);

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("could not be moved back", result.Reason);
        Assert.Empty(starter.Specs);
        Assert.True(Directory.Exists(archived));
    }

    [Fact]
    public async Task Resuming_a_session_in_neither_store_moves_nothing_and_is_refused_as_before()
    {
        var service = Service(new Scans(), agencyInstalled: false);

        var result = await service.LaunchAsync(Resume(Second), "phone").WaitAsync(Patience);

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.False(Directory.Exists(Path.Combine(f.CopilotHome, "session-state", Second)));
        Assert.False(Directory.Exists(Path.Combine(f.CopilotHome, "session-state-archive")));
    }

    [Theory]
    [InlineData("not-a-session", true)]
    [InlineData(First, false)]
    public async Task Only_a_Copilot_session_named_by_its_id_is_restored(string id, bool copilot)
    {
        var archived = Path.Combine(f.CopilotHome, "session-state-archive", id);
        Directory.CreateDirectory(archived);
        if (!copilot) { locator.Installed.Remove("copilot"); locator.Installed["claude"] = @"C:\fake\claude.exe"; }
        var service = Service(new Scans(), agencyInstalled: false);

        await service.LaunchAsync(Resume(id), "phone").WaitAsync(Patience);

        Assert.True(Directory.Exists(archived));
        Assert.False(Directory.Exists(Path.Combine(f.CopilotHome, "session-state", id)));
    }
}
