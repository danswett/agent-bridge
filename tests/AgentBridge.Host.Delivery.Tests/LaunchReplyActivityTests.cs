using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using System.Threading.Channels;
using Xunit;

public sealed partial class LaunchReplyActivityTests
{
    static readonly TimeSpan HangGuard = TimeSpan.FromMinutes(1);

    [Fact]
    public async Task A_startup_question_is_not_read_until_the_fake_screen_wait_has_passed()
    {
        var wait = TimeSpan.FromSeconds(2);
        await using var r = new Rig(remote: false, screenAfter: wait, readyWait: TimeSpan.FromSeconds(3));
        var began = r.Now;
        var reads = new List<DateTimeOffset>();
        r.ReadRows = () => { reads.Add(r.Now); return Rig.Trust; };

        await r.BeginAsync(followed: false);

        Assert.NotEmpty(reads);
        Assert.All(reads, at => Assert.Equal(began + wait, at));
        Assert.Single(r.Launcher.TrustQuestions());
        Assert.Empty(r.Typed);
    }

    [Fact]
    public async Task An_unregistered_launch_with_no_question_returns_unconfirmed_on_fake_time_and_is_followed_to_the_end()
    {
        await using var r = new Rig { Registers = false };
        var began = r.Now;

        await r.BeginAsync(followed: false);
        Assert.Equal(began + TimeSpan.FromSeconds(5), r.Now);
        await r.EndFollowingAsync();

        Assert.Contains(r.Logged, line => line.Contains("did not register within 1 minutes", StringComparison.Ordinal));
        Assert.DoesNotContain(r.Logged, line => line.Contains("following it failed", StringComparison.Ordinal));
        Assert.Empty(r.Typed);
    }

    [Fact]
    public async Task A_launch_decision_releases_the_clock_wait_before_the_outer_launch_continuation()
    {
        var time = new FakeTimeProvider();
        var clock = new FollowClock(time);
        var following = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decided = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = clock.WaitForPollAsync(following.Task, decided.Task);

        decided.SetResult();

        Assert.False(await waiting.WaitAsync(HangGuard));
        Assert.False(following.Task.IsCompleted);
        using var poll = clock.CreateTimer(_ => { }, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        Assert.True(await clock.WaitForPollAsync(following.Task));
    }

    [Fact]
    public async Task A_launch_with_an_unreadable_first_screen_is_observed_without_an_extra_screen_read()
    {
        await using var r = new Rig { Rows = null };
        await r.BeginAsync(followed: false);

        Assert.NotNull(r.Launcher.HeldForReply(Rig.Id));
        Assert.Empty(r.Typed);
    }

    [Theory]
    [InlineData(false, "tool")]
    [InlineData(true, "tool")]
    [InlineData(false, "argument")]
    [InlineData(true, "argument")]
    [InlineData(false, "turn")]
    [InlineData(true, "turn")]
    [InlineData(false, "subagent")]
    [InlineData(true, "subagent")]
    public async Task Own_activity_after_process_start_releases_pending_and_finished_launch_holds_without_a_new_prompt(bool followed, string activity)
    {
        await using var r = new Rig();
        var argumentPrompt = activity == "argument";
        // Already inside From, but after the process started and before Pending.At.
        if (argumentPrompt) { Fixture.Append(r.Events, Copilot.User("launch argument", 3599)); }
        var from = File.Exists(r.Events) ? new FileInfo(r.Events).Length : 0;
        await r.BeginAsync(followed, argumentPrompt ? "launch argument" : null);
        var ready = 0;
        r.Launcher.SeenReadyLate += _ => Interlocked.Increment(ref ready);
        if (!argumentPrompt)
        {
            Assert.NotNull(r.Launcher.HeldForReply(Rig.Id));
            Fixture.Append(r.Events, activity switch
            {
                "turn" => Copilot.TurnStart(3601),
                "subagent" => Copilot.SubagentStarted("task", "helper", 3601),
                _ => Copilot.ToolStart("work", "powershell", new { }, 3601),
            });
            if (activity == "tool") { Fixture.Append(r.Events, Copilot.ToolDone("work", 3602)); }
        }
        Assert.Empty(CopilotPrompts.Since(r.Events, from).Prompts);

        Assert.Null(r.Launcher.HeldForReply(Rig.Id));
        Assert.Null(r.Launcher.HeldForReply(Rig.Id));
        Assert.Equal(followed ? 0 : 1, ready);
        r.Rows = Rig.Ready;
        Assert.Equal(AnswerOutcome.Delivered, (await r.ReplyAsync()).Outcome);
        Assert.Single(r.Typed);
    }

    [Theory]
    [InlineData(false, "trust")]
    [InlineData(true, "trust")]
    [InlineData(false, "ask")]
    [InlineData(true, "ask")]
    [InlineData(false, "permission")]
    [InlineData(true, "permission")]
    public async Task Activity_never_lets_a_reply_answer_drawn_trust_or_an_open_question_or_permission(bool followed, string gate)
    {
        await using var r = new Rig();
        await r.BeginAsync(followed);
        Fixture.Append(r.Events, Copilot.ToolStart("work", "powershell", new { }, 3601), Copilot.ToolDone("work", 3602));
        r.Rows = gate == "trust" ? ["Confirm folder trust", "Do you trust the files in this folder?", "❯ 1. Yes"] : Rig.Ready;
        if (gate == "ask") { Fixture.Append(r.Events, Copilot.ToolStart("question", "ask_user", new { message = "Which?" }, 3603, agentId: "helper")); }
        if (gate == "permission") { Fixture.Append(r.Events, Copilot.Event("permission.requested", new { requestId = "permission", permissionRequest = new { kind = "shell" } }, 3603)); }

        Assert.Equal(AnswerOutcome.Refused, (await r.ReplyAsync()).Outcome);
        Assert.Empty(r.Typed);
    }

    [Theory]
    [InlineData(false, "missing")]
    [InlineData(true, "missing")]
    [InlineData(false, "unreadable")]
    [InlineData(true, "unreadable")]
    [InlineData(false, "resume")]
    [InlineData(true, "resume")]
    [InlineData(false, "resume-only")]
    [InlineData(true, "resume-only")]
    public async Task Missing_or_unreadable_events_old_activity_and_resume_alone_do_not_release_a_launch(bool followed, string evidence)
    {
        await using var r = new Rig();
        if (evidence == "resume") { Fixture.Append(r.Events, Copilot.User("old prompt", 1), Copilot.TurnStart(2), Copilot.ToolStart("old", "powershell", new { }, 3), Copilot.ToolDone("old", 4)); }
        await r.BeginAsync(followed);
        if (evidence == "unreadable") { Directory.CreateDirectory(r.Events); }
        if (evidence.StartsWith("resume", StringComparison.Ordinal)) { Fixture.Append(r.Events, Copilot.Event("session.resume", new { }, 3601)); }

        Assert.NotNull(r.Launcher.HeldForReply(Rig.Id));
        Assert.Equal(AnswerOutcome.Refused, (await r.ReplyAsync()).Outcome);
        Assert.Empty(r.Typed);
    }

    // #3538: a launched session that is plainly working (it wrote tool events) and has an open question or permission
    // request is refused, rightly (a reply could answer it), but never as "still starting" or "never showed it was ready":
    // it is waiting for an answer, and the words must say so for as long as it is.
    [Theory]
    [InlineData(false, "ask")]
    [InlineData(true, "ask")]
    [InlineData(false, "permission")]
    [InlineData(true, "permission")]
    public async Task A_working_launch_with_an_open_question_or_permission_is_waiting_for_an_answer_not_starting(bool followed, string gate)
    {
        await using var r = new Rig();
        await r.BeginAsync(followed);
        Fixture.Append(r.Events, Copilot.ToolStart("work", "powershell", new { }, 3601), Copilot.ToolDone("work", 3602));
        r.Rows = Rig.Ready;
        if (gate == "ask") { Fixture.Append(r.Events, Copilot.ToolStart("question", "ask_user", new { message = "Which?" }, 3603, agentId: "helper")); }
        else { Fixture.Append(r.Events, Copilot.Event("permission.requested", new { requestId = "permission", permissionRequest = new { kind = "shell" } }, 3603)); }

        var result = await r.ReplyAsync();

        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Empty(r.Typed);
        Assert.Contains("waiting for an answer", result.Reason);
        Assert.DoesNotContain("still starting", result.Reason);
        Assert.DoesNotContain("never showed", result.Reason);
    }

    // The same launch with no activity at all, and nothing open, is still starting: those words stay for it.
    [Fact]
    public async Task A_launch_with_no_activity_and_nothing_open_is_still_said_to_be_starting()
    {
        await using var r = new Rig();
        await r.BeginAsync(followed: false);
        r.Rows = Rig.Ready;

        var result = await r.ReplyAsync();

        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Contains("still starting", result.Reason);
    }

    // #3538: a first reply the host cannot yet tell is safe says WHICH check failed, so a sender or a person can act.
    [Theory]
    [InlineData(true, "could not read the session's screen")]
    [InlineData(false, "does not see the session's input box")]
    public async Task A_first_reply_held_for_the_screen_names_the_check_that_failed(bool unreadable, string words)
    {
        await using var r = new Rig();
        await r.BeginAsync(followed: true);
        r.Replier.LaunchHeld = null;
        r.Rows = unreadable ? null : [];

        var result = await r.ReplyAsync();

        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Empty(r.Typed);
        Assert.Contains(words, result.Reason);
        Assert.DoesNotContain("still starting", result.Reason);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_first_reply_still_requires_a_readable_real_composer_with_or_without_activity(bool activity, bool unreadable)
    {
        await using var r = new Rig();
        await r.BeginAsync(followed: true);
        r.Replier.LaunchHeld = null;
        if (activity) { Fixture.Append(r.Events, Copilot.ToolStart("work", "powershell", new { }, 3601), Copilot.ToolDone("work", 3602)); }
        r.Rows = unreadable ? null : [];

        Assert.Equal(AnswerOutcome.Refused, (await r.ReplyAsync()).Outcome);
        Assert.Empty(r.Typed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Activity_written_during_the_startup_screen_probe_releases_only_a_safe_first_reply(bool asking)
    {
        await using var r = new Rig();
        await r.BeginAsync(followed: true);
        r.Replier.LaunchHeld = null;
        var reads = 0;
        r.ReadRows = () =>
        {
            if (++reads != 2) { return Rig.Ready; }
            Assert.False(File.Exists(r.Events));
            Fixture.Append(r.Events, Copilot.ToolStart("work", "powershell", new { }, 3601));
            if (asking) { Fixture.Append(r.Events, Copilot.ToolStart("question", "ask_user", new { message = "Which?" }, 3602)); }
            return null;
        };

        Assert.Equal(asking ? AnswerOutcome.Refused : AnswerOutcome.Delivered, (await r.ReplyAsync()).Outcome);
        Assert.Equal(asking ? 0 : 1, r.Typed.Count);
    }

    // #4742: a launch left waiting at a startup question for four hours was logged like a merely slow one.
    [Theory]
    [InlineData(true, "trust", "a folder-trust question")]
    [InlineData(false, "trust", "a folder-trust question")]
    [InlineData(false, "bypass", "a Bypass Permissions question")]
    [InlineData(false, "hooks", "a hooks-review question")]
    [InlineData(false, "trust-then-unreadable", "a folder-trust question")]
    [InlineData(true, "handed-on", "a folder-trust question")]
    public async Task Following_that_ends_at_a_startup_question_logs_that_the_process_was_still_at_it(bool registers, string screen, string question)
    {
        await using var r = new Rig { Registers = registers, HandsOn = screen == "handed-on" };
        r.Rows = screen switch
        {
            "bypass" => [" WARNING: Claude Code running in Bypass Permissions mode", " ❯ 1. No, exit", "   2. Yes, I accept"],
            "hooks" => ["Hooks need review"],
            _ => Rig.Trust,
        };
        await r.BeginAsync(followed: false);
        // A window that can't be read has not shown that the question went away.
        if (screen == "trust-then-unreadable") { r.Rows = null; }

        await r.EndFollowingAsync();

        var line = Assert.Single(r.Logged, l => l.EndsWith("stopped watching", StringComparison.Ordinal));
        // A launcher that handed its session on and exited: the process asking is the session's.
        var pid = screen == "handed-on" ? 4002 : 4001;
        Assert.EndsWith($": Copilot: pid {pid} was still at {question} when last read; stopped watching", line);
    }

    [Theory]
    [InlineData(true, "registered, but its window was not seen ready within 1 minutes")]
    [InlineData(false, "(pid 4001) did not register within 1 minutes")]
    public async Task Following_that_ends_after_the_question_left_the_window_logs_the_generic_line(bool registers, string words)
    {
        await using var r = new Rig { Registers = registers };
        r.Rows = Rig.Trust;
        await r.BeginAsync(followed: false);
        r.Rows = [];

        await r.EndFollowingAsync();

        var line = Assert.Single(r.Logged, l => l.EndsWith("stopped watching", StringComparison.Ordinal));
        Assert.Contains(words, line);
        Assert.DoesNotContain("still at", line);
    }

    // LaunchFlow's synthetic registration and Reply fixture's transcript confirmation, no relay or real console.
    sealed class Rig : IAsyncDisposable, IAgentStarter, IAgentLocator, ICommandRunner, IConsoleInjector, IAgentHaBridgeProbe, ITargetGuard, ILaunchAccount
    {
        public const string Id = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
        public static readonly string[] Ready = ["╻▄▄▄▄▄▄▄▄", "┃", "╹▀▀▀▀▀▀▀▀", " ← open sidebar · Interactive · Allow All · / commands · ? help · tab next tab"];
        public static readonly string[] Trust = ["Confirm folder trust", "Do you trust the files in this folder?", "❯ 1. Yes"];
        // False: the agent runs, but no session of it ever appears.
        public bool Registers = true;
        // True: the started process (4001) exits at once and the session runs in another (4002).
        public bool HandsOn;
        public bool Gone;
        public readonly HashSet<DateTimeOffset> Exited = [];
        public DateTimeOffset LastStartedAt;
        public Guid LastRequest;
        public bool SupportsStartupTrees { get; }
        public Exception? StartFailure;
        // This machine lets the device "phone" answer folder-trust questions.
        public bool Remote;
        public DateTimeOffset Now => f.Time.GetUtcNow();
        static readonly TimeSpan RegistrationWait = TimeSpan.FromSeconds(5);
        // Copilot's trust dialog read in full, so every look at it is the same question.
        public string[] WholeTrust => ["Confirm folder trust", "", workspace, "", "Copilot can read files in this folder and, with your permission, edit them or run code and shell commands. It will", "remember your permissions for the rest of this session.", "", "Do you trust the files in this folder?", "", "❯ 1. Yes", "  2. Yes, and remember this folder for future sessions", "  3. No (Esc)", ""];
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Logged = new();
        readonly Fixture f = new();
        readonly SessionSource source;
        readonly FollowClock clock;
        Task following = Task.CompletedTask;
        Task decided = Task.CompletedTask;
        TaskCompletionSource followingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool atPoll;
        readonly CancellationTokenSource stopping = new();
        readonly string workspace;
        public readonly LaunchService Launcher;
        public readonly ReplyService Replier;
        public readonly List<KeyPlan> Typed = [];
        public IReadOnlyList<string>? Rows = [];
        public Func<IReadOnlyList<string>?>? ReadRows;
        public string Events { get; }
        public string StartupFolder => Path.Combine(f.Root, "launch-startup");

        public Rig() : this(false) { }

        public Rig(bool remote, int mostListed = 16, TimeSpan? screenAfter = null, TimeSpan? readyWait = null,
            Func<Started, IStartupProcessTree?>? startupTree = null, bool startupStorage = true)
        {
            SupportsStartupTrees = startupTree is not null;
            Remote = remote;
            workspace = Directory.CreateDirectory(Path.Combine(f.Root, "workspace")).FullName;
            Events = f.CopilotSession(Id, null);
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(Events)!, "workspace.yaml"), $"id: {Id}\ncwd: '{workspace}'\nsummary: Launch activity\n");
            source = f.Source();
            clock = new(f.Time);
            var gate = new DeliveryGate();
            Launcher = new(gate, source, this, this, this, this, new AgencyCatalog(this), new LaunchServiceOptions
            {
                Time = clock,
                FollowingStarted = (task, decision) => { following = task; decided = decision; followingStarted.SetResult(); },
                MachineName = "Test box",
                MostLeftListed = mostListed,
                Config = LaunchConfig.Default with { Workspaces = [new("App", workspace, false)], RemoteFolderTrust = remote, RemoteFolderTrustDevices = remote ? ["phone"] : [] },
                CopilotHome = f.CopilotHome,
                ClaudeHome = f.ClaudeHome,
                CodexHome = f.CodexHome,
                PlatformSupported = true,
                IsSystemDirectory = _ => false,
                RegistrationWait = RegistrationWait,
                ReadyWait = readyWait ?? TimeSpan.Zero,
                ScreenAfter = screenAfter ?? TimeSpan.Zero,
                // Once at the start, and once more when a test runs the following out.
                ScreenEvery = TimeSpan.FromSeconds(30),
                PollInterval = TimeSpan.FromSeconds(1),
                FollowFor = TimeSpan.FromMinutes(1),
                ExitGrace = TimeSpan.Zero,
                ProvenanceFile = startupStorage ? Path.Combine(f.Root, "provenance.json") : null,
                StartupTreeOpener = startupTree,
            }, log: Logged.Enqueue, account: this);
            Replier = new(gate, source, f.Processes, this, this, this, new ReplyOptions
            {
                CopilotHome = f.CopilotHome,
                PlatformSupported = true,
                PreRead = false,
                ConfirmTimeout = TimeSpan.FromSeconds(1),
                PollInterval = TimeSpan.FromMilliseconds(1),
                Time = f.Time,
            })
            { LaunchHeld = Launcher.HeldForReply, Stopping = stopping.Token };
        }

        public async Task BeginAsync(bool followed, string? prompt = null)
        {
            await BeginLaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Resume = Id, Prompt = prompt });
            if (followed) { await FinishFollowingAsync(); }
        }

        public async Task EndFollowingAsync() => await FinishFollowingAsync();

        public async Task BeginCodexAsync()
        {
            await BeginLaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "codex", Workspace = "App", Prompt = "go" });
        }

        async Task BeginLaunchAsync(LaunchRequest request)
        {
            LastRequest = Guid.Parse(request.Request!);
            Assert.True(following.IsCompleted);
            followingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            atPoll = false;
            var result = Launcher.LaunchAsync(request, "fixture");
            await Task.WhenAny(result, followingStarted.Task).WaitAsync(HangGuard);
            Assert.True(followingStarted.Task.IsCompleted, "the launch returned without starting its follower");
            await followingStarted.Task;
            var deadline = Now + RegistrationWait;
            while (!decided.IsCompleted)
            {
                // At the deadline the follower may publish its next poll before LaunchAsync's
                // continuation decides, so the decision is awaited rather than time advanced.
                if (Now >= deadline) { await decided.WaitAsync(HangGuard); break; }
                var reached = await ReachPollAsync(decided);
                if (decided.IsCompleted) { break; }
                Assert.True(reached, "the follower ended before deciding the launch");
                AdvancePoll(TimeSpan.FromSeconds(1));
            }
            Assert.Equal(LaunchOutcome.Unconfirmed, (await result.WaitAsync(HangGuard)).Outcome);
            Assert.True(await ReachPollAsync(), "the follower ended before arming its next poll");
        }

        public async Task EndCodexFollowingAsync(Func<bool>? until = null)
        {
            await FinishFollowingAsync();
            Assert.True(until?.Invoke() ?? true);
        }

        public void Advance(TimeSpan by) => f.Time.Advance(by);

        public async Task LeaveAsync()
        {
            f.Processes.Exit(AgentKind.Copilot, 4001);
            await source.RefreshAsync();
            Assert.Null(source.Get(Id));
        }

        public async Task RegisterAsync(int pid = 4001, bool codex = false)
        {
            if (codex)
            {
                const string session = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
                var transcript = f.CodexTranscript(session);
                Fixture.Append(transcript, Codex.Line("session_meta", new { id = session, cwd = workspace }, 0));
                f.CodexRegistration(session, pid, transcript, updated: Now);
                f.Processes.Run(AgentKind.Codex, pid, "codex", Now);
            }
            else
            {
                f.CopilotSession(Id, pid, lockWrite: Now);
                f.Processes.Run(AgentKind.Copilot, pid, $"copilot --session-id {Id}", Now);
            }
            await source.RefreshAsync();
            Assert.Contains(source.Snapshot(), s => s.Agent == (codex ? AgentKind.Codex : AgentKind.Copilot));
        }

        async Task FinishFollowingAsync()
        {
            while (!following.IsCompleted)
            {
                if (!await ReachPollAsync()) { break; }
                AdvancePoll(TimeSpan.FromMinutes(1));
            }
            await following;
        }

        async Task<bool> ReachPollAsync(Task? decision = null)
        {
            if (!atPoll) { atPoll = await clock.WaitForPollAsync(following, decision); }
            return atPoll;
        }

        void AdvancePoll(TimeSpan by)
        {
            Assert.True(atPoll);
            atPoll = false;
            f.Time.Advance(by);
        }

        public Task<ReplyResult> ReplyAsync() => Replier.ReplyAsync(new ReplyRequest { Id = Id, Request = Guid.NewGuid().ToString(), Text = "continue" }).WaitAsync(HangGuard);
        public string? Unavailable() => null;
        public string? Active() => null;
        public string? Refuse(int pid) => null;
        public string? Find(Launcher launcher, AgentConfig config) => launcher.Id is "copilot" or "codex" ? $@"C:\fake\{launcher.Id}.exe" : null;
        public bool? Owns(Started started, int processId) => processId == started.ProcessId;
        public string? CommandLine(StartSpec spec, out string? problem) { problem = null; return "synthetic copilot"; }
        public bool Running(Started started) => !Gone && !Exited.Contains(started.StartedAt) && (!HandsOn || started.ProcessId != 4001);
        public Started Start(StartSpec spec)
        {
            if (StartFailure is { } failure) { throw failure; }
            var began = LastStartedAt = f.Time.GetUtcNow().AddSeconds(-2);
            if (Registers)
            {
                var pid = HandsOn ? 4002 : 4001;
                f.CopilotSession(Id, pid, lockWrite: f.Time.GetUtcNow());
                f.Processes.Run(AgentKind.Copilot, pid, $"copilot --session-id {Id}", began);
            }
            return new(4001, began) { Tree = SupportsStartupTrees ? "Local\\AgentBridge.Startup." + Guid.NewGuid().ToString("N") : null };
        }
        public Task<LaunchAccount> CheckAsync(string? login, CancellationToken ct) => Task.FromResult(LaunchAccount.Allowed("synthetic-test-token"));
        public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct = default) => Task.FromResult(new CommandResult(true, false, 0, """{"sessions":[]}"""));
        public Task<ConsoleScreen> ReadScreenAsync(int pid, CancellationToken ct = default)
        {
            var rows = ReadRows is { } read ? read() : Rows;
            return Task.FromResult(new ConsoleScreen(rows, rows is null ? "unreadable" : null));
        }
        public Task<InjectionResult> InjectAsync(int pid, KeyPlan plan, CancellationToken ct = default)
        {
            if (plan.Proceed?.Invoke() is { } why) { return Task.FromResult(new InjectionResult(InjectionStatus.NothingTyped, why)); }
            Typed.Add(plan);
            Fixture.Append(Events, Copilot.User(plan.Sends[0].Text, 3605));
            return Task.FromResult(new InjectionResult(InjectionStatus.Typed, "synthetic"));
        }
        public async ValueTask DisposeAsync()
        {
            stopping.Cancel();
            await FinishFollowingAsync();
            await source.DisposeAsync();
            Launcher.Startup?.Dispose();
            stopping.Dispose();
            f.Dispose();
        }
    }

    sealed class FollowClock(FakeTimeProvider time) : TimeProvider
    {
        readonly Channel<bool> polls = Channel.CreateUnbounded<bool>();
        public async Task<bool> WaitForPollAsync(Task following, Task? decided = null)
        {
            using var stop = new CancellationTokenSource();
            var poll = polls.Reader.ReadAsync(stop.Token).AsTask();
            var ended = decided is null ? following : Task.WhenAny(following, decided);
            try
            {
                await Task.WhenAny(poll, ended).WaitAsync(HangGuard);
            }
            finally { stop.Cancel(); }
            try
            {
                await poll;
                return true;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                if (following.IsCompleted) { await following; }
                return false;
            }
        }

        public override DateTimeOffset GetUtcNow() => time.GetUtcNow();
        public override long GetTimestamp() => time.GetTimestamp();
        public override long TimestampFrequency => time.TimestampFrequency;
        public override TimeZoneInfo LocalTimeZone => time.LocalTimeZone;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = time.CreateTimer(callback, state, dueTime, period);
            if (dueTime == TimeSpan.FromSeconds(1)) { Assert.True(polls.Writer.TryWrite(true)); }
            return timer;
        }
    }
}
