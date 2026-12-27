using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #1291 (#95 S1): launch.options answers within a whole-call budget even while a folder check is stuck,
// offering only the sessions whose folders were checked. Every wait below is on a data event
// (the stuck check being reached, the call returning, the log line); the budget is a fake clock's.
public sealed partial class LaunchFlowTests
{
    const string Newest = "11111111-1111-4111-8111-111111111111";
    const string Stuck = "22222222-2222-4222-8222-222222222222";
    const string Oldest = "33333333-3333-4333-8333-333333333333";

    sealed class Held
    {
        public readonly TaskCompletionSource Reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ManualResetEventSlim Release = new();
        public readonly System.Collections.Concurrent.ConcurrentQueue<string?> Checked = new();
        public readonly TaskCompletionSource<string> Logged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly System.Threading.Channels.Channel<bool> Chosen = System.Threading.Channels.Channel.CreateUnbounded<bool>();
    }

    // newest first: App (checked), API (the stuck one when hold), App (older).
    async Task<(LaunchService Service, FakeTimeProvider Time, Held Held)> BudgetedAsync(bool hold, Action? onHeld = null, Func<Held, IInputOwnership>? ownership = null, int? resumeCount = null, Func<Held, IHeadlessLauncher>? headless = null)
    {
        var now = DateTimeOffset.UtcNow;
        Resumable(Newest, app, "Newest", now.AddHours(-1));
        Resumable(Stuck, api, "Stuck", now.AddHours(-2));
        Resumable(Oldest, app, "Oldest", now.AddHours(-3));
        await source.RefreshAsync();
        var held = new Held();
        var time = new FakeTimeProvider(now);
        var service = new LaunchService(source, probe, screens, starter, locator, new AgencyCatalog(agency), new LaunchServiceOptions
        {
            Time = time,
            CopilotHome = f.CopilotHome,
            ClaudeHome = f.ClaudeHome,
            CodexHome = f.CodexHome,
            Config = Config(c => resumeCount is { } n ? c with { ResumeCount = n } : c),
            PlatformSupported = true,
            IsSystemDirectory = _ => false,
            PassEnded = () => held.Ended.TrySetResult(),
            InputOwnership = ownership?.Invoke(held),
            Headless = headless?.Invoke(held),
            HeadlessOn = headless is null ? null : () => true,
            AdmissionChosen = reused => held.Chosen.Writer.TryWrite(reused),
            BeforeFolderCheck = (folder, _) =>
            {
                held.Checked.Enqueue(folder);
                if (hold && folder == api)
                {
                    held.Reached.TrySetResult();
                    onHeld?.Invoke();
                    // A stuck git cannot be cancelled mid-call, so this does not watch the token either.
                    held.Release.Wait();
                }
            },
        }, log: line => { if (line.Contains("left out")) { held.Logged.TrySetResult(line); } });
        return (service, time, held);
    }

    [Fact]
    public async Task A_stuck_folder_check_leaves_launch_options_returning_at_the_budget_with_the_checked_sessions_only()
    {
        var (service, time, held) = await BudgetedAsync(hold: true);
        try
        {
            var call = service.OptionsResolvedAsync();
            await held.Reached.Task.WaitAsync(Patience);
            Assert.False(call.IsCompleted);

            time.Advance(TimeSpan.FromSeconds(60));
            var resolved = await call.WaitAsync(Patience);

            Assert.Equal([Newest], resolved.Options.Resumable.Select(r => r.Id));
            Assert.Equal(new ResumableIncomplete(2, "deadline"), resolved.Options.ResumableIncomplete);
            Assert.DoesNotContain("Stuck", System.Text.Json.JsonSerializer.Serialize(resolved.Options.ResumableIncomplete, AgentBridge.Protocol.ProtocolJson.Options));
            Assert.Equal(new LaunchService.Omission(2, "deadline"), resolved.Omitted);
            Assert.Contains("left out 2 resumable sessions", await held.Logged.Task.WaitAsync(Patience));
        }
        finally { held.Release.Set(); }
    }

    sealed class OwnsAllBut(params string[] free) : IInputOwnership
    {
        public bool InboxOwns(string sessionId) => !free.Contains(sessionId);
    }

    // #8484 review: inbox-owned sessions among the newest 200 approved do not use up the pass, leaving an older one, here another agent's, unoffered.
    [Fact]
    public async Task Owned_sessions_filling_the_newest_200_approved_still_leave_older_ones_offered()
    {
        const string Free = "55555555-5555-4555-8555-555555555555";
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        ClaudeResumable(Free, app, "Free");
        File.SetLastWriteTimeUtc(Path.Combine(f.ClaudeHome, "projects", "-" + Path.GetFileName(app), Free + ".jsonl"), DateTime.UtcNow.AddDays(-1));
        var (service, _, _) = await BudgetedAsync(hold: false, ownership: _ => new OwnsAllBut(Free));
        for (var i = 0; i < 200; i++) { Resumable($"44444444-4444-4444-8444-{i:D12}", app, $"Owned {i}", DateTimeOffset.UtcNow.AddMinutes(-10).AddSeconds(-i)); }

        var resolved = await service.OptionsResolvedAsync();

        Assert.Equal([Free], resolved.Options.Resumable.Select(r => r.Id));
    }

    // #8484 review: unbudgeted (a transfer), an ownership not read is not counted as offerable, so the walk does not stop before a session
    // launch.options would list.
    [Fact]
    public async Task A_transfer_still_finds_an_older_session_behind_200_owned_ones()
    {
        const string Free = "55555555-5555-4555-8555-555555555555";
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        ClaudeResumable(Free, app, "Free");
        File.SetLastWriteTimeUtc(Path.Combine(f.ClaudeHome, "projects", "-" + Path.GetFileName(app), Free + ".jsonl"), DateTime.UtcNow.AddDays(-1));
        var (service, _, _) = await BudgetedAsync(hold: false, ownership: _ => new OwnsAllBut(Free), resumeCount: 1);
        for (var i = 0; i < 200; i++) { Resumable($"44444444-4444-4444-8444-{i:D12}", app, $"Owned {i}", DateTimeOffset.UtcNow.AddMinutes(-10).AddSeconds(-i)); }

        var (entry, _, problem) = await service.TransferableAsync(Free).WaitAsync(Patience);

        Assert.Null(problem);
        Assert.Equal(Free, entry!.Id);
    }

    // #9595 review: unbudgeted, a transfer's pass still ends once the newest 200 approved hold enough to offer, so an older
    // folder's stuck check behind them cannot hold it.
    [Fact]
    public async Task A_transfer_stops_its_pass_at_the_newest_200_approved_before_an_older_stuck_folder()
    {
        var (service, _, held) = await BudgetedAsync(hold: true, resumeCount: 1);
        try
        {
            // Another agent's older session, in the folder whose check never returns, behind Newest and 199 more approved.
            const string Claude = "55555555-5555-4555-8555-555555555555";
            locator.Installed["claude"] = @"C:\fake\claude.exe";
            ClaudeResumable(Claude, api, "Claude");
            File.SetLastWriteTimeUtc(Path.Combine(f.ClaudeHome, "projects", "-" + Path.GetFileName(api), Claude + ".jsonl"), DateTime.UtcNow.AddDays(-1));
            for (var i = 0; i < 199; i++) { Resumable($"44444444-4444-4444-8444-{i:D12}", app, $"Recent {i}", DateTimeOffset.UtcNow.AddMinutes(-10).AddSeconds(-i)); }
            // 202 Copilot folders, all written within milliseconds: the store reads only the newest 200 by folder time, so which two
            // drop was a tie. Dated as their sessions are, the 199 and Newest are the 200 read.
            var now = DateTime.UtcNow;
            Directory.SetLastWriteTimeUtc(Path.Combine(f.CopilotHome, "session-state", Newest), now.AddHours(-1));
            Directory.SetLastWriteTimeUtc(Path.Combine(f.CopilotHome, "session-state", Stuck), now.AddHours(-2));
            Directory.SetLastWriteTimeUtc(Path.Combine(f.CopilotHome, "session-state", Oldest), now.AddHours(-3));
            service.Resumable.Forget();
            const string Target = "44444444-4444-4444-8444-000000000000";

            var (entry, _, problem) = await service.TransferableAsync(Target).WaitAsync(Patience);

            Assert.Null(problem);
            Assert.Equal(Target, entry!.Id);
            Assert.False(held.Reached.Task.IsCompleted);
        }
        finally { held.Release.Set(); }
    }

    // #8484 review: a live session among the newest 200 approved is never offered, so it does not count toward ending the pass either.
    [Fact]
    public async Task A_live_session_among_the_newest_200_approved_still_leaves_an_older_one_offered()
    {
        const string Free = "55555555-5555-4555-8555-555555555555";
        const string Running = "33333333-3333-4333-8333-333333333333";
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        ClaudeResumable(Free, app, "Free");
        File.SetLastWriteTimeUtc(Path.Combine(f.ClaudeHome, "projects", "-" + Path.GetFileName(app), Free + ".jsonl"), DateTime.UtcNow.AddDays(-1));
        // Live first: its fixture record is of a folder nobody approved, so the session's own record is written back after.
        Live(Running, 900);
        Resumable(Running, app, "Running", DateTimeOffset.UtcNow.AddMinutes(-5));
        var (service, _, _) = await BudgetedAsync(hold: false, ownership: _ => new OwnsAllBut(Free, Running), resumeCount: 1);
        // With the fixture's two Copilot sessions and Running, 200: all the Copilot store reads.
        for (var i = 0; i < 197; i++) { Resumable($"44444444-4444-4444-8444-{i:D12}", app, $"Owned {i}", DateTimeOffset.UtcNow.AddMinutes(-10).AddSeconds(-i)); }

        var resolved = await service.OptionsResolvedAsync();

        Assert.Equal([Free], resolved.Options.Resumable.Select(r => r.Id));
    }

    // #8484 review: a session already live when the pass starts is never offered, so its ownership is not read and cannot use up the budget.
    [Fact]
    public async Task A_live_sessions_ownership_is_not_read_by_the_options_pass()
    {
        Live(Newest, 901);
        AskedOwnership? owners = null;
        var (service, _, _) = await BudgetedAsync(hold: false, ownership: _ => owners = new AskedOwnership());

        var resolved = await service.OptionsResolvedAsync();

        Assert.Equal([Stuck, Oldest], resolved.Options.Resumable.Select(r => r.Id));
        Assert.Equal([Stuck, Oldest], owners!.Asked);
    }

    // #8484 review: a resume of a session its keeper holds is refused before any folder is checked for the resume list.
    [Fact]
    public async Task A_resume_of_an_owned_session_is_refused_before_any_folder_check()
    {
        var (service, _, held) = await BudgetedAsync(hold: false, ownership: _ => new OwnsAllBut(Newest, Oldest));

        var refused = await service.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Stuck, Prompt = "carry on", Permissions = "ask" }, "test").WaitAsync(Patience);

        Assert.Equal((LaunchOutcome.Refused, LaunchService.HeadlessUnavailableReason), (refused.Outcome, refused.Reason));
        Assert.Empty(held.Checked);
        Assert.Empty(starter.Specs);
    }

    // #9537: a resume by id looks up only the session it names, so another session's stuck folder check does not hold it.
    [Fact]
    public async Task A_resume_by_id_is_not_held_by_another_sessions_stuck_folder_check()
    {
        var (service, _, held) = await BudgetedAsync(hold: true);
        try
        {
            var refused = await service.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "codex", Resume = Oldest, Prompt = "carry on", Permissions = "ask" }, "test").WaitAsync(Patience);

            // Refused at Settle, after the lookup: codex is not installed here.
            Assert.Equal(LaunchOutcome.Refused, refused.Outcome);
            Assert.Contains("not installed", refused.Reason);
            Assert.Empty(held.Checked);
        }
        finally { held.Release.Set(); }
    }

    // #9584 review: a resume by id lists only its own session, so its title is the bounded label the list gives, not the raw summary.
    [Fact]
    public async Task A_resume_by_ids_refusal_names_the_session_by_its_bounded_title()
    {
        const string Long = "44444444-4444-4444-8444-444444444444";
        Resumable(Long, app, new string('x', 2000), DateTimeOffset.UtcNow.AddHours(-4));
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        var (service, _, _) = await BudgetedAsync(hold: false);
        var refused = await service.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "claude", Resume = Long, Prompt = "carry on", Permissions = "ask" }, "test").WaitAsync(Patience);

        Assert.Equal(LaunchOutcome.Refused, refused.Outcome);
        var title = refused.Reason!.Split('\'')[1];
        Assert.Equal(LaunchProtocol.MaxLabel, title.Length);
        Assert.EndsWith("...", title);
    }

    sealed class OwnsOnceTaken(string id, Func<bool> taken) : IInputOwnership
    {
        public bool InboxOwns(string sessionId) => sessionId == id && taken();
    }

    // #9541 review: a session its keeper takes, and that turns up live, while the resume list is read is still refused as headless with
    // its Open target, not as the generic already-running one.
    [Fact]
    public async Task A_resume_whose_session_its_keeper_takes_during_the_resume_list_read_is_refused_as_still_headless()
    {
        var taken = false;
        // #9584: a resume by id reads no resume list, so the keeper takes the session during the resolve's agent lookup instead.
        var (service, _, _) = await BudgetedAsync(hold: false, ownership: _ => new OwnsOnceTaken(Stuck, () => Volatile.Read(ref taken)));
        locator.Finding = () => { if (!Volatile.Read(ref taken)) { Volatile.Write(ref taken, true); Live(Stuck, 902); } };

        var refused = await service.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Stuck, Prompt = "carry on", Permissions = "ask" }, "test").WaitAsync(Patience);

        Assert.True(Volatile.Read(ref taken));
        Assert.Equal((LaunchOutcome.Refused, IInputOwnership.ConsoleRetired, Stuck), (refused.Outcome, refused.Code, refused.Session));
        Assert.Empty(starter.Specs);
    }

    // #8484 review: sessions left out at the budget and ones whose ownership could not be read are counted apart, and the log names both.
    [Fact]
    public async Task A_budget_omission_and_an_unreadable_ownership_store_are_both_reported()
    {
        var (service, time, held) = await BudgetedAsync(hold: true, ownership: _ => new AgentBridge.Host.InboxInputOwnership(() => throw new IOException("locked"), _ => { }));
        try
        {
            var call = service.OptionsResolvedAsync();
            await held.Reached.Task.WaitAsync(Patience);
            time.Advance(TimeSpan.FromSeconds(60));
            var resolved = await call.WaitAsync(Patience);

            Assert.Equal(new LaunchService.Omission(3, "unreadable: IOException", 1), resolved.Omitted);
            var line = await held.Logged.Task.WaitAsync(Patience);
            Assert.Contains("1 whose input ownership could not be read (IOException)", line);
            Assert.Contains("2 whose folders were not checked within 60 s", line);
        }
        finally { held.Release.Set(); }
    }

    [Fact]
    public async Task A_pass_the_caller_stopped_waiting_for_starts_no_further_folder_check()
    {
        var (service, time, held) = await BudgetedAsync(hold: true);
        var call = service.OptionsResolvedAsync();
        await held.Reached.Task.WaitAsync(Patience);
        time.Advance(TimeSpan.FromSeconds(60));
        await call.WaitAsync(Patience);

        held.Release.Set();
        // The worker, once let go, sees its token and stops: its last check is the stuck one.
        await held.Ended.Task.WaitAsync(Patience);
        Assert.Equal([app, api], held.Checked);
    }

    [Fact]
    public async Task A_fast_pass_is_unchanged_by_the_budget()
    {
        var (service, _, held) = await BudgetedAsync(hold: false);

        var resolved = await service.OptionsResolvedAsync();

        Assert.Equal([Newest, Stuck, Oldest], resolved.Options.Resumable.Select(r => r.Id));
        Assert.Null(resolved.Omitted);
        Assert.Null(resolved.Options.ResumableIncomplete);
        Assert.False(held.Logged.Task.IsCompleted);
    }

    // #8564 (Eng R7b, option c): a session's ownership is read in the approval pass, under the same budget.
    // InboxOwns stuck on one session (an inbox scan or SQLite under a shared lock) holds it there.
    sealed class StuckOwnership(Held held, bool watchToken) : IInputOwnership
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Asked = new();
        public CancellationToken Token;

        public bool InboxOwns(string sessionId)
        {
            Asked.Enqueue(sessionId);
            if (sessionId == Stuck)
            {
                held.Reached.TrySetResult();
                held.Release.Wait();
            }
            return false;
        }

        public OwnershipRead Read(string sessionId, CancellationToken cancellationToken)
        {
            if (!watchToken) { return ((IInputOwnership)this).Read(sessionId); }
            if (sessionId == Stuck) { Token = cancellationToken; }
            cancellationToken.ThrowIfCancellationRequested();
            return ((IInputOwnership)this).Read(sessionId);
        }
    }

    [Fact]
    public async Task A_stuck_ownership_read_returns_at_the_budget_with_only_the_fully_checked_sessions()
    {
        StuckOwnership? owners = null;
        var (service, time, held) = await BudgetedAsync(hold: false, ownership: h => owners = new StuckOwnership(h, watchToken: false));
        try
        {
            var call = service.OptionsResolvedAsync();
            await held.Reached.Task.WaitAsync(Patience);
            Assert.False(call.IsCompleted);

            time.Advance(TimeSpan.FromSeconds(60));
            var resolved = await call.WaitAsync(Patience);

            // Newest was approved and read; Stuck's read never finished, so it and Oldest are not offered.
            Assert.Equal([Newest], resolved.Options.Resumable.Select(r => r.Id));
            Assert.Equal(new LaunchService.Omission(2, "deadline"), resolved.Omitted);
            Assert.Equal([Newest, Stuck], owners!.Asked);
        }
        finally { held.Release.Set(); }
    }

    [Fact]
    public async Task The_ownership_read_is_given_the_budget_token()
    {
        StuckOwnership? owners = null;
        var (service, time, held) = await BudgetedAsync(hold: false, ownership: h => owners = new StuckOwnership(h, watchToken: true));
        try
        {
            var call = service.OptionsResolvedAsync();
            await held.Reached.Task.WaitAsync(Patience);
            Assert.False(owners!.Token.IsCancellationRequested);

            time.Advance(TimeSpan.FromSeconds(60));
            await call.WaitAsync(Patience);

            Assert.True(owners.Token.IsCancellationRequested);
        }
        finally { held.Release.Set(); }
    }

    // #8584 review: an unbudgeted resolve (a transfer, a resume) reads ownership only for the sessions it offers, so a stuck
    // read past the resume count does not hold it.
    [Fact]
    public async Task An_unbudgeted_resolve_reads_no_ownership_past_the_sessions_it_offers()
    {
        StuckOwnership? owners = null;
        var (service, _, held) = await BudgetedAsync(hold: false, ownership: h => owners = new StuckOwnership(h, watchToken: false), resumeCount: 1);
        try
        {
            var (entry, _, problem) = await service.TransferableAsync(Newest).WaitAsync(Patience);

            Assert.Null(problem);
            Assert.Equal(Newest, entry!.Id);
            Assert.Equal([Newest], owners!.Asked);
        }
        finally { held.Release.Set(); }
    }

    // #8584 review: the headless admission reads the launch store under the same lock a stuck ownership read waits on.
    sealed class StuckAdmission(Held held) : IHeadlessLauncher
    {
        public readonly TaskCompletionSource Asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public bool Composed => true;
        public string? Admits()
        {
            Interlocked.Increment(ref Calls);
            Asked.TrySetResult();
            held.Release.Wait();
            return null;
        }
        public Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct) => throw new InvalidOperationException("not launched here");
    }

    [Fact]
    public async Task A_headless_admission_behind_the_same_held_lock_does_not_hold_launch_options_past_its_budget()
    {
        var (service, time, held) = await BudgetedAsync(hold: false, ownership: h => new StuckOwnership(h, watchToken: false), headless: h => new StuckAdmission(h));
        try
        {
            var call = service.OptionsResolvedAsync();
            await held.Reached.Task.WaitAsync(Patience);
            time.Advance(TimeSpan.FromSeconds(60));
            var resolved = await call.WaitAsync(Patience);

            Assert.Null(resolved.Options.Headless);
            Assert.Null(resolved.Options.HeadlessPermissions);
            Assert.Equal([Newest], resolved.Options.Resumable.Select(r => r.Id));
        }
        finally { held.Release.Set(); }
    }

    [Fact]
    public async Task A_stuck_headless_admission_alone_returns_at_the_budget_with_the_headless_option_hidden()
    {
        StuckAdmission? admission = null;
        var (service, time, held) = await BudgetedAsync(hold: false, headless: h => admission = new StuckAdmission(h));
        try
        {
            var call = service.OptionsResolvedAsync();
            await admission!.Asked.Task.WaitAsync(Patience);
            Assert.False(call.IsCompleted);

            time.Advance(TimeSpan.FromSeconds(60));
            var resolved = await call.WaitAsync(Patience);

            Assert.Null(resolved.Options.Headless);
            Assert.Equal([Newest, Stuck, Oldest], resolved.Options.Resumable.Select(r => r.Id));
        }
        finally { held.Release.Set(); }
    }

    // #8484 review: a later refresh while the admission is still stuck waits on that same check rather than start another blocked worker.
    [Fact]
    public async Task A_refresh_during_a_stuck_headless_admission_starts_no_second_check()
    {
        StuckAdmission? admission = null;
        var (service, time, held) = await BudgetedAsync(hold: false, headless: h => admission = new StuckAdmission(h));
        try
        {
            var first = service.OptionsResolvedAsync();
            await admission!.Asked.Task.WaitAsync(Patience);
            Assert.False(await held.Chosen.Reader.ReadAsync().AsTask().WaitAsync(Patience));
            time.Advance(TimeSpan.FromSeconds(60));
            await first.WaitAsync(Patience);

            var second = service.OptionsResolvedAsync();
            // #9596 review: the second refresh has chosen the check still running before its budget is run out.
            Assert.True(await held.Chosen.Reader.ReadAsync().AsTask().WaitAsync(Patience));
            time.Advance(TimeSpan.FromSeconds(60));
            var resolved = await second.WaitAsync(Patience);

            Assert.Null(resolved.Options.Headless);
            Assert.Equal(1, Volatile.Read(ref admission.Calls));
        }
        finally { held.Release.Set(); }
    }

    [Fact]
    public async Task The_callers_own_cancellation_still_throws_and_is_not_a_partial_list()
    {
        using var cancel = new CancellationTokenSource();
        // Cancel at the held check, not from a continuation competing with its blocked worker.
        var (service, _, held) = await BudgetedAsync(hold: true, onHeld: cancel.Cancel);
        try
        {
            Assert.False(cancel.IsCancellationRequested);
            var call = service.OptionsResolvedAsync(cancel.Token);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(Patience));
            Assert.True(held.Reached.Task.IsCompletedSuccessfully);
            Assert.True(cancel.IsCancellationRequested);
            Assert.False(held.Release.IsSet);
            Assert.False(held.Ended.Task.IsCompleted);
        }
        finally
        {
            held.Release.Set();
            cancel.Cancel();
            if (held.Reached.Task.IsCompletedSuccessfully) { await held.Ended.Task.WaitAsync(Patience); }
        }
    }

    // Blocks the resume's first ownership read, which comes before the session is looked up.
    sealed class WaitsOnRead(string id, Held held) : IInputOwnership
    {
        public bool InboxOwns(string sessionId)
        {
            if (sessionId == id) { held.Reached.TrySetResult(); held.Release.Wait(); }
            return false;
        }
    }

    // #8170 read: a resume is held from retention before its session is looked up, not only once it starts, so a read that waits
    // cannot let retention archive the folder the launch is about to resume. (#9537: a resume no longer walks the folder checks.)
    [Fact]
    public async Task A_resume_waiting_before_its_lookup_is_already_held_from_retention()
    {
        var (service, _, held) = await BudgetedAsync(hold: false, ownership: h => new WaitsOnRead(Stuck, h));
        // Vetoed at dispatch, so nothing starts once the check is let go.
        var launch = service.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Resume = Stuck }, "test", () => "test veto");
        try
        {
            await held.Reached.Task.WaitAsync(Patience);
            Assert.True(service.LaunchHolds(Stuck));
        }
        finally { held.Release.Set(); }
        Assert.Equal(LaunchOutcome.Refused, (await launch.WaitAsync(Patience)).Outcome);
        Assert.Empty(starter.Specs);
    }
}
