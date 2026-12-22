using AgentBridge.App.Core;
using AgentBridge.HostLauncher;
using Xunit;

// U4 N1: the launcher image's watchdog and observer modes take only a profile, find their installation from the image,
// and keep the observer a singleton.
public sealed class ObserverModeTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("observer-mode-").FullName;
    public ObserverModeTests() => File.WriteAllText(Path.Combine(root, "Update.exe"), "");
    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void The_installation_is_the_root_images_own()
    {
        Assert.Equal((root, "work"), ObserverMode.Parse([ObserverMode.Observer, "--profile", "work"], root));
        Assert.Equal((root, "work"), ObserverMode.Parse([ObserverMode.Watchdog, "--profile", "work"], root));
    }

    // A slot's or legacy current's processes are a switch's to end: the update's own never run from there.
    [Theory]
    [InlineData("slots/0.2.0-abc")]
    [InlineData("current")]
    public void Only_the_root_image_runs_the_modes(string folder)
    {
        // Even beside an Update.exe of its own: a slot or legacy current is never the root.
        var image = Directory.CreateDirectory(Path.Combine(root, folder)).FullName;
        File.WriteAllText(Path.Combine(image, "Update.exe"), "");

        Assert.Null(ObserverMode.Parse([ObserverMode.Observer, "--profile", "work"], image));
    }

    // Recovery counts this observer and the watchdog its readiness names, each by exact start, as no root alias; nothing
    // else, and nothing when readiness cannot be read.
    [Theory]
    [InlineData(10, 100L, true)]
    [InlineData(20, 200L, true)]
    [InlineData(30, 300L, false)]
    [InlineData(10, 101L, false)]
    [InlineData(20, 201L, false)]
    public void The_updates_own_processes_are_this_observer_and_its_watchdog(int pid, long started, bool control)
    {
        var ready = new UpdateObserver.Readiness(new(20, 200), new(10, 100));

        Assert.Equal(control, ObserverMode.ControlOf(new(10, 100), () => ready)(pid, started));
    }

    // The observer's recovery is given exactly that: its own identity and its readiness.
    [Fact]
    public void The_observers_recovery_counts_its_own_processes_as_no_alias()
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(repo.FullName, "AgentBridge.slnx"))) { repo = repo.Parent ?? throw new IOException("repository root not found"); }

        Assert.Contains("control: ControlOf(self, new UpdateObserver(root).Read)",
            File.ReadAllText(Path.Combine(repo.FullName, "src", "AgentBridge.HostLauncher", "ObserverMode.cs")));
    }

    [Fact]
    public void Readiness_that_cannot_be_read_names_no_watchdog()
    {
        Assert.False(ObserverMode.ControlOf(new(10, 100), () => throw new InvalidDataException("damaged"))(20, 200));
        Assert.False(ObserverMode.ControlOf(new(10, 100), () => null)(20, 200));
        Assert.True(ObserverMode.ControlOf(new(10, 100), () => throw new IOException("locked"))(10, 100));
    }

    [Theory]
    [InlineData("--update-observer-v1", "--profile", "..\\other")]
    [InlineData("--update-observer-v1", "--root", "work")]
    [InlineData("--update-observer-v2", "--profile", "work")]
    [InlineData("--update-observer-v1", "--profile", "work", "extra")]
    [InlineData("--update-observer-v1")]
    public void Anything_else_is_refused(params string[] args) => Assert.Null(ObserverMode.Parse(args, root));

    // The committer helper's run: its ask on the command line, from the root image only.
    [Fact]
    public void The_committer_helper_takes_its_ask_from_the_root_image_only()
    {
        var next = new SlotPointer.Target(new SlotPreparation.Prepared($"slots/0.2.0-{new string('a', 64)}", "0.2.0",
            new(PackageDigest.Sha256, new string('a', 64)), "identity"), "packages/0.2.0.nupkg");
        var ask = new CommitHelper.Ask("fedcba9876543210fedcba9876543210", 2, 1, next);
        string[] args = [ObserverMode.Commit, "--profile", "work", "--ask", CommitHelper.Encode(ask)];

        Assert.Equal((root, "work", ask), ObserverMode.ParseCommit(args, root));
        Assert.Null(ObserverMode.ParseCommit(args, Directory.CreateDirectory(Path.Combine(root, "current")).FullName));
        Assert.Null(ObserverMode.ParseCommit([ObserverMode.Commit, "--profile", "work", "--ask", "damaged"], root));
        Assert.Null(ObserverMode.ParseCommit([ObserverMode.Commit, "--profile", "work"], root));
        Assert.True(ObserverMode.Requested(args));
    }

    [Fact]
    public void An_image_outside_an_installation_is_refused() =>
        Assert.Null(ObserverMode.Parse([ObserverMode.Observer, "--profile", "work"], Directory.CreateTempSubdirectory("not-installed-").FullName));

    [Fact]
    public void The_watchdog_keeps_the_observer_running_from_the_same_image()
    {
        var image = Path.Combine(root, "agent-bridge-hostw.exe");
        var info = ObserverMode.ObserverStart(image, "work");

        Assert.Equal((image, root), (info.FileName, info.WorkingDirectory));
        Assert.Equal([ObserverMode.Observer, "--profile", "work"], info.ArgumentList);
        Assert.Equal((false, true), (info.UseShellExecute, info.CreateNoWindow));
    }

    [Fact]
    public async Task A_second_observer_leaves_at_once()
    {
        // Held on a thread of the test's own: a mutex is its thread's.
        using var release = new ManualResetEventSlim();
        using var holding = new ManualResetEventSlim();
        var holder = new Thread(() => { using var held = new UpdateObserver(root).Take(TimeSpan.Zero); holding.Set(); release.Wait(TimeSpan.FromSeconds(30)); }) { IsBackground = true };
        holder.Start();
        Assert.True(holding.Wait(TimeSpan.FromSeconds(10)));
        var ran = false;
        try
        {
            Assert.Equal(0, await ObserverMode.ObserveAsync(root, root, "work", _ => { }, CancellationToken.None, () => { ran = true; throw new InvalidOperationException(); })
                .WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.False(ran);
        }
        finally { release.Set(); holder.Join(TimeSpan.FromSeconds(10)); }
    }

    [Fact]
    public async Task The_observer_holds_the_singleton_while_its_loop_runs()
    {
        using var stop = new CancellationTokenSource();
        var looking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        UpdateObserverLoop.Adapters Adapters()
        {
            looking.TrySetResult();
            return new(_ => throw new InvalidOperationException(), (_, _) => true, new(_ => false, _ => false, _ => { }), _ => false, (_, _) => true);
        }

        var run = Task.Run(() => ObserverMode.ObserveAsync(root, root, "work", _ => { }, stop.Token, Adapters));
        await looking.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var other = Task.Run(() => { var taken = new UpdateObserver(root).Take(TimeSpan.Zero); taken?.Dispose(); return taken; });
        Assert.Null(await other.WaitAsync(TimeSpan.FromSeconds(10)));
        stop.Cancel();

        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // Program's top-level code is read: the modes run before any forwarding to a slot.
    [Fact]
    public void The_launcher_runs_the_modes_before_the_stable_entry_forwards()
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(repo.FullName, "AgentBridge.slnx"))) { repo = repo.Parent ?? throw new IOException("repository root not found"); }
        var program = File.ReadAllText(Path.Combine(repo.FullName, "src", "AgentBridge.HostLauncher", "Program.cs"));

        var modes = program.IndexOf("if (ObserverMode.Requested(args)) { return await ObserverMode.RunAsync(args); }", StringComparison.Ordinal);
        Assert.InRange(modes, 0, program.IndexOf("StableEntryMode.RunGuardedAsync", StringComparison.Ordinal));
    }

    // One watchdog per user root: a second leaves at once, starting no observer.
    [Fact]
    public async Task A_second_watchdog_leaves_at_once()
    {
        using var release = new ManualResetEventSlim();
        using var holding = new ManualResetEventSlim();
        var holder = new Thread(() => { using var held = new UpdateObserver(root).TakeWatchdog(TimeSpan.Zero); holding.Set(); release.Wait(TimeSpan.FromSeconds(30)); }) { IsBackground = true };
        holder.Start();
        Assert.True(holding.Wait(TimeSpan.FromSeconds(10)));
        var starts = 0;
        try
        {
            Assert.Equal(0, await ObserverMode.WatchAsync(root, _ => { }, CancellationToken.None, () => { starts++; throw new InvalidOperationException(); })
                .WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(0, starts);
        }
        finally { release.Set(); holder.Join(TimeSpan.FromSeconds(10)); }
    }

    [Fact]
    public async Task The_watchdog_holds_its_singleton_while_it_watches()
    {
        using var stop = new CancellationTokenSource();
        var starting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = ObserverMode.WatchAsync(root, _ => { }, stop.Token, () => { starting.TrySetResult(); throw new InvalidOperationException("no observer here"); });
        await starting.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var other = Task.Run(() => { var taken = new UpdateObserver(root).TakeWatchdog(TimeSpan.Zero); taken?.Dispose(); return taken; });
        Assert.Null(await other.WaitAsync(TimeSpan.FromSeconds(10)));
        stop.Cancel();
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // N5b: the switch's trigger names a package by full path, its release and its SHA-256, from the root image only.
    static readonly string Hex = new('a', 64);
    string[] Trigger(string package = "", string version = "0.2.0", string hex = "") =>
        [ObserverMode.Switch, "--profile", "work", "--package", package is "" ? Path.Combine(root, "p.nupkg") : package, "--version", version, "--sha256", hex is "" ? Hex : hex];

    [Fact]
    public void The_trigger_takes_a_package_its_release_and_its_digest()
    {
        Assert.True(ObserverMode.Requested(Trigger()));
        Assert.Equal((root, "work", Path.Combine(root, "p.nupkg"), "0.2.0", new PackageDigest(PackageDigest.Sha256, Hex), "explicit"), ObserverMode.ParseSwitch(Trigger(), root));
    }

    // U7a: whether a person asked or the install window started it; anything else is refused.
    [Theory]
    [InlineData("explicit", "explicit")]
    [InlineData("window", "window")]
    [InlineData("Window", null)]
    [InlineData("later", null)]
    public void The_trigger_says_who_started_it(string given, string? taken) =>
        Assert.Equal(taken, ObserverMode.ParseSwitch([.. Trigger(), "--trigger", given], root)?.Trigger);

    [Fact]
    public void A_trigger_naming_no_trigger_after_its_flag_or_more_after_it_is_refused()
    {
        Assert.Null(ObserverMode.ParseSwitch([.. Trigger(), "--trigger"], root));
        Assert.Null(ObserverMode.ParseSwitch([.. Trigger(), "--trigger", "window", "--extra"], root));
    }

    // Slot activation off (or unreadable): nothing staged, nothing asked, and the exit tells the caller to install the
    // legacy way.
    [Fact]
    public async Task With_slot_activation_off_nothing_is_staged_and_the_exit_says_so()
    {
        var log = new List<string>();
        var (staged, asked) = (false, false);
        Task<string?> Ask(SlotPointer.Target _) { asked = true; return Task.FromResult<string?>(null); }

        Assert.Equal(ObserverMode.Off, await ObserverMode.SwitchAsync(() => false, () => { staged = true; return Next; }, Ask, log.Add));
        Assert.Equal(ObserverMode.Off, await ObserverMode.SwitchAsync(() => throw new IOException("unreadable"), () => { staged = true; return Next; }, Ask, log.Add));
        Assert.False(staged);
        Assert.False(asked);
        Assert.Equal(["update switch: slot activation is off; nothing staged", "update switch: slot activation is off; nothing staged"], log);
    }

    // A window trigger outside its window or under the person's hold stages nothing and asks for nothing: the exit says it
    // is not now (the caller waits for the window, as for no failure), not that it failed.
    [Fact]
    public async Task A_trigger_not_eligible_now_stages_nothing_and_the_exit_says_not_now()
    {
        var log = new List<string>();
        var (staged, asked) = (false, false);

        Assert.Equal(ObserverMode.NotNow, await ObserverMode.SwitchAsync(() => true, () => { staged = true; return Next; },
            _ => { asked = true; return Task.FromResult<string?>(null); }, log.Add, eligible: () => "outside-install-window"));
        Assert.False(staged);
        Assert.False(asked);
        Assert.Equal(["update switch: not now: outside-install-window; nothing staged"], log);
    }

    [Theory]
    [InlineData("p.nupkg", "0.2.0", "")]
    [InlineData("", "0.0.0", "")]
    [InlineData("", "0.2.0", "abc")]
    [InlineData("", "0.2.0", "zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    public void A_trigger_with_a_relative_package_an_unknown_release_or_a_bad_digest_is_refused(string package, string version, string hex) =>
        Assert.Null(ObserverMode.ParseSwitch(Trigger(package, version, hex), root));

    [Fact]
    public void A_trigger_from_a_slot_or_with_more_arguments_is_refused()
    {
        var slot = Directory.CreateDirectory(Path.Combine(root, "slots", "0.1.0-abc")).FullName;
        File.WriteAllText(Path.Combine(slot, "Update.exe"), "");

        Assert.Null(ObserverMode.ParseSwitch(Trigger(), slot));
        Assert.Null(ObserverMode.ParseSwitch([.. Trigger(), "--extra"], root));
    }

    static readonly SlotPointer.Target Next = new(new SlotPreparation.Prepared($"slots/0.2.0-{Hex}", "0.2.0",
        new(PackageDigest.Sha256, Hex), "identity"), "packages/0.2.0.nupkg");

    // A slot that cannot be prepared asks for nothing; otherwise the requester's answer is the exit, each said in the log.
    [Fact]
    public async Task A_package_that_cannot_be_prepared_asks_for_no_switch()
    {
        var log = new List<string>();
        var asked = false;

        Assert.Equal(1, await ObserverMode.SwitchAsync(() => true, () => throw new PackageMismatchException("changed"), _ => { asked = true; return Task.FromResult<string?>(null); }, log.Add));
        Assert.False(asked);
        Assert.Contains("no slot prepared: PackageMismatchException: changed", Assert.Single(log));
    }

    [Fact]
    public async Task A_package_missing_a_manifest_member_is_said_and_is_a_failure()
    {
        var log = new List<string>();

        Assert.Equal(1, await ObserverMode.SwitchAsync(() => true, () => throw new KeyNotFoundException("runtimeTarget"), _ => Task.FromResult<string?>(null), log.Add));
        Assert.Contains("no slot prepared: KeyNotFoundException: runtimeTarget", Assert.Single(log));
    }

    [Theory]
    [InlineData(null, 0, "update switch: 0.2.0 published")]
    [InlineData("watchdog-not-ready: x", 1, "update switch: 0.2.0 not published: watchdog-not-ready: x")]
    public async Task The_requesters_answer_is_the_triggers_exit(string? refused, int code, string said)
    {
        var log = new List<string>();
        SlotPointer.Target? asked = null;

        Assert.Equal(code, await ObserverMode.SwitchAsync(() => true, () => Next, next => { asked = next; return Task.FromResult(refused); }, log.Add));
        Assert.Equal(Next, asked);
        Assert.Equal([said], log);
    }

    // A request that fails rather than refuses is said and is a failure, never an unlogged crash.
    [Fact]
    public async Task A_request_that_fails_is_said_and_is_a_failure()
    {
        var log = new List<string>();

        Assert.Equal(1, await ObserverMode.SwitchAsync(() => true, () => Next, _ => throw new System.ComponentModel.Win32Exception(5, "denied"), log.Add));
        Assert.Equal(["update switch: 0.2.0 not published: Win32Exception: denied"], log);
    }
}

