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
    ProfileApps Apps => new(() => "AgentBridge.exe", () => running ? [profile.ToUpperInvariant()] : []) { AnswerWait = TimeSpan.FromSeconds(8), ExitWait = TimeSpan.FromSeconds(5), Poll = TimeSpan.FromMilliseconds(20) };

    // The asked app, on its own thread: holds its instance mutex and quit event, answers the first
    // request with `why`, and quits (lets go of its mutex) only when it answered nothing.
    Task AskedApp(string? why, int answerAfterMs = 0)
    {
        using var ready = new ManualResetEventSlim();
        var app = Task.Factory.StartNew(() =>
        {
            running = true;
            try
            {
                using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, ProfileApps.QuitEventName(profile));
                ready.Set();
                if (!quit.WaitOne(TimeSpan.FromSeconds(10))) { return; }
                var request = ProfileApps.TakeRequest(folder) ?? throw new InvalidOperationException("no request");
                Thread.Sleep(answerAfterMs);
                ProfileApps.Answer(folder, request, why);
                if (why is null) { running = false; }
                else { Thread.Sleep(300); }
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
        await app;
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
        Assert.Equal(nonce, ProfileApps.TakeRequest(folder));
        Assert.Null(ProfileApps.TakeRequest(folder));
    }

    [Fact]
    public async Task An_app_that_took_the_request_before_the_update_was_given_up_is_waited_out_when_it_accepts()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var app = AskedApp(null, answerAfterMs: 500);
        using var givenUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        Assert.Null(await Apps.QuitForUpdateAsync(profile, folder, givenUp.Token));

        Assert.Empty(Apps.Open());
        await app;
    }

    [Fact]
    public async Task A_request_nobody_took_is_void_once_the_update_is_given_up()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, ProfileApps.QuitEventName(profile));
        running = true;
        using var givenUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Apps.QuitForUpdateAsync(profile, folder, givenUp.Token));

        Assert.Null(ProfileApps.TakeRequest(folder));
    }
}