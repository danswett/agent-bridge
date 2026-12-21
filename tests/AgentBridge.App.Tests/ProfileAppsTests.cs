using AgentBridge.App.Core;
using Xunit;

// #7004: another profile's app asked to quit for an update, over its named event and the files in
// its profile's folder, answered as the asked app answers.
public sealed class ProfileAppsTests : IDisposable
{
    readonly string profile = "pa" + Guid.NewGuid().ToString("N")[..8];
    readonly string folder = Path.Combine(Path.GetTempPath(), "abq-" + Guid.NewGuid().ToString("N")[..8]);

    public ProfileAppsTests() => Directory.CreateDirectory(folder);
    public void Dispose() => Directory.Delete(folder, recursive: true);

    // The installation's other apps as the process scan would see them: the asked one while it runs.
    volatile bool running;
    // Answer-by is 3 s before the asker stops waiting, so 5 s here.
    ProfileApps Apps => new(() => "AgentBridge.exe", () => running ? [profile.ToUpperInvariant()] : [])
    { AnswerWait = TimeSpan.FromSeconds(8), ExitWait = TimeSpan.FromSeconds(5), Poll = TimeSpan.FromMilliseconds(20) };

    // The asked app, on its own thread: listens on its quit event, takes the first request, answers it
    // with `why` (once `answerWhen` is set, if given), and quits only when its answer says it may. The
    // task's result is what the answer came to.
    Task<string?> AskedApp(string? why, ManualResetEventSlim? answerWhen = null, ManualResetEventSlim? took = null)
    {
        using var ready = new ManualResetEventSlim();
        var app = Task.Factory.StartNew(() =>
        {
            running = true;
            try
            {
                using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, ProfileApps.QuitEventName(profile));
                ready.Set();
                if (!quit.WaitOne(TimeSpan.FromSeconds(10))) { throw new InvalidOperationException("never asked"); }
                var request = ProfileApps.TakeRequest(folder) ?? throw new InvalidOperationException("no request");
                took?.Set();
                answerWhen?.Wait(TimeSpan.FromSeconds(10));
                var sent = ProfileApps.Answer(folder, request, why);
                if (sent is null) { running = false; }
                else { Thread.Sleep(300); }
                return sent;
            }
            finally { running = false; }
        }, TaskCreationOptions.LongRunning);
        ready.Wait(TimeSpan.FromSeconds(5));
        return app;
    }
    [Fact]
    public async Task An_app_that_answers_nothing_has_quit_when_asked()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var app = AskedApp(null);
        Assert.Equal([profile.ToUpperInvariant()], Apps.Open());

        // Asked under the folder's name, whatever casing the app was started with.
        Assert.Null(await Apps.QuitForUpdateAsync(profile, folder, CancellationToken.None));

        Assert.Empty(Apps.Open());
        Assert.Null(await app);
    }

    [Fact]
    public async Task An_app_that_will_not_quit_says_why_in_one_plain_line()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var app = AskedApp("a reply is being written in it\r\n\u0007");

        Assert.Equal("a reply is being written in it", await Apps.QuitForUpdateAsync(profile, folder, CancellationToken.None));
        await app;
    }

    [Fact]
    public async Task An_app_that_cannot_be_asked_is_not_taken_for_one_that_quit()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        running = true;

        Assert.Equal("it is a version that cannot be asked to close for an update", await Apps.QuitForUpdateAsync(profile, folder, CancellationToken.None));
    }

    [Fact]
    public async Task A_folder_that_cannot_be_written_is_said_plainly()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, ProfileApps.QuitEventName(profile));
        running = true;

        Assert.Equal("its profile's folder could not be written to ask it",
            await Apps.QuitForUpdateAsync(profile, Path.Combine(folder, "missing", "profile"), CancellationToken.None));
        Assert.False(quit.WaitOne(0));
    }

    [Fact]
    public async Task An_app_that_took_the_request_cannot_accept_once_the_update_is_given_up()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var took = new ManualResetEventSlim();
        using var answerWhen = new ManualResetEventSlim();
        var app = AskedApp(null, answerWhen, took);
        using var givenUp = new CancellationTokenSource();
        var asking = Apps.QuitForUpdateAsync(profile, folder, givenUp.Token);
        Assert.True(took.Wait(TimeSpan.FromSeconds(5)));
        givenUp.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking);
        // Accepting now, well inside its answer-by time, is sent as a refusal: the app stays open.
        answerWhen.Set();
        Assert.Equal("the update stopped waiting for its answer", await app);
    }

    [Fact]
    public async Task An_acceptance_published_after_the_asker_ran_out_of_time_is_a_refusal()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, ProfileApps.QuitEventName(profile));
        running = true;
        var apps = new ProfileApps(() => "AgentBridge.exe", () => [profile]) { AnswerWait = TimeSpan.FromSeconds(1), Poll = TimeSpan.FromMilliseconds(20) };
        var asking = apps.QuitForUpdateAsync(profile, folder, CancellationToken.None);
        Assert.True(quit.WaitOne(TimeSpan.FromSeconds(5)));
        var request = ProfileApps.TakeRequest(folder);
        Assert.NotNull(request);

        Assert.Equal("it did not answer within 1 seconds", await asking);
        // Its deadline checked in time, then held up past the asker's: its acceptance still cannot land.
        Assert.Equal("the update stopped waiting for its answer", ProfileApps.Answer(folder, request, null, request.AnswerBy.AddSeconds(-1)));
    }
    [Fact]
    public async Task An_ask_that_cannot_be_closed_keeps_the_app_in_view_until_it_can()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var took = new ManualResetEventSlim();
        using var answerWhen = new ManualResetEventSlim();
        var app = AskedApp(null, answerWhen, took);
        using var givenUp = new CancellationTokenSource();
        var asking = Apps.QuitForUpdateAsync(profile, folder, givenUp.Token);
        Assert.True(took.Wait(TimeSpan.FromSeconds(5)));
        var dir = new DirectoryInfo(folder);
        var deny = new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.CreateFiles, System.Security.AccessControl.AccessControlType.Deny);
        var acl = dir.GetAccessControl();
        acl.AddAccessRule(deny);
        dir.SetAccessControl(acl);
        try
        {
            givenUp.Cancel();
            // The folder refuses the closing answer: not given up on while the app could still accept.
            await Task.Delay(500);
            Assert.False(asking.IsCompleted);
        }
        finally
        {
            acl.RemoveAccessRule(deny);
            dir.SetAccessControl(acl);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking);
        answerWhen.Set();
        Assert.Equal("the update stopped waiting for its answer", await app);
    }

    [Fact]
    public async Task An_ask_never_closed_ends_by_waiting_out_an_exit_its_app_may_have_agreed_to()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, ProfileApps.QuitEventName(profile));
        running = true;
        var apps = new ProfileApps(() => "AgentBridge.exe", () => running ? [profile] : [])
        { AnswerWait = TimeSpan.FromSeconds(1), ExitWait = TimeSpan.FromSeconds(1), Poll = TimeSpan.FromMilliseconds(20) };
        var asking = apps.QuitForUpdateAsync(profile, folder, CancellationToken.None);
        Assert.True(quit.WaitOne(TimeSpan.FromSeconds(5)));
        Assert.NotNull(ProfileApps.TakeRequest(folder));
        var dir = new DirectoryInfo(folder);
        var deny = new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.CreateFiles, System.Security.AccessControl.AccessControlType.Deny);
        var acl = dir.GetAccessControl();
        acl.AddAccessRule(deny);
        dir.SetAccessControl(acl);
        try
        {
            Assert.Equal("it agreed to close but was still open 1 seconds later", await asking.WaitAsync(TimeSpan.FromSeconds(20)));
        }
        finally
        {
            acl.RemoveAccessRule(deny);
            dir.SetAccessControl(acl);
        }
    }
    [Fact]
    public async Task An_answer_that_is_there_but_never_readable_is_waited_out_as_an_acceptance()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, ProfileApps.QuitEventName(profile));
        running = true;
        var apps = new ProfileApps(() => "AgentBridge.exe", () => running ? [profile] : [])
        { AnswerWait = TimeSpan.FromSeconds(1), ExitWait = TimeSpan.FromSeconds(1), Poll = TimeSpan.FromMilliseconds(20) };
        var asking = apps.QuitForUpdateAsync(profile, folder, CancellationToken.None);
        Assert.True(quit.WaitOne(TimeSpan.FromSeconds(5)));
        var request = ProfileApps.TakeRequest(folder)!;
        using (new FileStream(Path.Combine(folder, "app.update-quit.answer." + request.Nonce), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            Assert.Equal("it agreed to close but was still open 1 seconds later", await asking.WaitAsync(TimeSpan.FromSeconds(20)));
        }
    }
    [Fact]
    public void An_acceptance_held_up_until_after_its_deadline_is_a_refusal_however_it_was_published()
    {
        var request = new QuitRequest(Guid.NewGuid().ToString("N"), DateTime.UtcNow);
        var times = new Queue<DateTime>([request.AnswerBy.AddSeconds(-1), request.AnswerBy.AddMilliseconds(1)]);

        Assert.Equal("the update stopped waiting for its answer", ProfileApps.Answer(folder, request, null, () => times.Dequeue()));
    }

    [Fact]
    public async Task A_request_nobody_took_is_void_at_once_once_the_update_is_given_up()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, ProfileApps.QuitEventName(profile));
        running = true;
        using var givenUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var started = DateTime.UtcNow;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Apps.QuitForUpdateAsync(profile, folder, givenUp.Token));

        // Not waited out to the asker's 8 s: given up at once.
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(6));
        Assert.Null(ProfileApps.TakeRequest(folder));
    }

    [Fact]
    public async Task An_update_given_up_before_asking_signals_nothing()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, ProfileApps.QuitEventName(profile));
        running = true;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Apps.QuitForUpdateAsync(profile, folder, new CancellationToken(canceled: true)));

        Assert.False(quit.WaitOne(0));
        Assert.Null(ProfileApps.TakeRequest(folder));
    }

    [Fact]
    public void Only_a_well_formed_request_its_asker_still_waits_for_is_taken_and_only_once()
    {
        var request = Path.Combine(folder, "app.update-quit.request");
        var by = DateTime.UtcNow.AddSeconds(10).Ticks;
        File.WriteAllText(request, $"../not-a-nonce {by}");
        Assert.Null(ProfileApps.TakeRequest(folder));
        var nonce = Guid.NewGuid().ToString("N");
        // Past the time its asker still waits: never taken, so a late answer cannot quit the app.
        File.WriteAllText(request, $"{nonce} {by}");
        Assert.Null(ProfileApps.TakeRequest(folder, DateTime.UtcNow.AddSeconds(11)));
        File.WriteAllText(request, $"{nonce} {by}");
        Assert.Equal(nonce, ProfileApps.TakeRequest(folder)?.Nonce);
        Assert.Null(ProfileApps.TakeRequest(folder));
    }

    [Fact]
    public void An_acceptance_after_its_answer_by_time_is_sent_as_a_refusal()
    {
        var request = new QuitRequest(Guid.NewGuid().ToString("N"), DateTime.UtcNow);

        var sent = ProfileApps.Answer(folder, request, null, DateTime.UtcNow.AddSeconds(1));

        Assert.Equal("the update stopped waiting for its answer", sent);
        Assert.Equal(request.Nonce + "\nthe update stopped waiting for its answer", File.ReadAllText(Path.Combine(folder, "app.update-quit.answer." + request.Nonce)));
        var inTime = new QuitRequest(Guid.NewGuid().ToString("N"), DateTime.UtcNow.AddSeconds(10));
        Assert.Null(ProfileApps.Answer(folder, inTime, null));
        // Answered once: a second answer to the same ask cannot land over the first.
        Assert.Equal("a reply is being written in it", ProfileApps.Answer(folder, inTime, "a reply is being written in it"));
        Assert.Equal("the update stopped waiting for its answer", ProfileApps.Answer(folder, inTime, null));
    }
}
