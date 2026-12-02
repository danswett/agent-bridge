using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Local;
using Xunit;

// #3305 S2b (design/script-credentials-run.md sections 4 and 8, owner answers Q-run-3 and Q-run-4, 2026-11-24): the person sees what will run, one Confirm starts at most one
// elevated step (the only thing that shows the Windows prompt), and the host mints only after that step reports done.
[Trait("Category", "Network")]
public sealed class ScriptTaskPressModelTests : IAsyncLifetime
{
    const string Sid = "S-1-5-21-1-2-3-1000";
    const string Pwsh = @"C:\Program Files\PowerShell\7\pwsh.exe";
    const string InstallPath = @"C:\Program Files\Slipgates\script-run\script-run.exe";
    const string Script = @"C:\Program Files\Slipgates\fleet\Cycle.ps1";
    const string Extra = @"C:\Program Files\Slipgates\fleet\lib.ps1";

    readonly FakeHost host = new();
    readonly Launchers launchers = new();
    readonly Elevation elevation = new();
    readonly List<(string Op, JsonElement Data)> calls = [];
    HostConnection connection = null!;
    string? refuseAdd;

    public async Task InitializeAsync()
    {
        host.Capabilities.Add(HostOps.ScriptCredentialsCapability);
        host.On(HostOps.ScriptConfirm, d => { calls.Add((HostOps.ScriptConfirm, d.Clone())); return new { confirm = "c-1" }; });
        host.On(HostOps.ScriptAdd, d =>
        {
            calls.Add((HostOps.ScriptAdd, d.Clone()));
            return refuseAdd is { } why ? throw new InvalidOperationException(why) : new { name = "dispatcher" };
        });
        host.Start();
        connection = host.Connect();
        await Wait.UntilAsync(() => connection.State == LinkState.Connected, "connected");
    }

    public async Task DisposeAsync() { await connection.DisposeAsync(); await host.DisposeAsync(); }

    static LauncherFile Build(string version, char hash = 'a', string path = @"C:\App\script-run.exe") => new(path, System.Version.Parse(version), new string(hash, 64));

    sealed class Launchers : ILauncherFiles
    {
        public LauncherFile? OfferedFile = Build("1.2.0");
        public LauncherFile? InstalledFile;
        public LauncherFile? Offered() => OfferedFile;
        public LauncherFile? Installed() => InstalledFile;
    }

    sealed class Elevation : IScriptTaskElevation
    {
        public List<ElevatedRequest> Requests { get; } = [];
        public Func<Task<ElevatedResult>> Answer = () => Task.FromResult(ElevatedResult.Done);
        public Task<ElevatedResult> RunAsync(ElevatedRequest request, CancellationToken ct) { Requests.Add(request); return Answer(); }
    }

    ScriptTaskPressModel Model() => new(connection, launchers, elevation, Sid, Pwsh, InstallPath);
    static ScriptTaskPreview Preview(ScriptTaskPressModel model) => Assert.IsType<ScriptTaskPreview>(model.Preview("dispatcher", Script, [Extra], 5));

    [Fact]
    public void Nothing_is_offered_without_a_shipped_launcher_and_making_or_previewing_never_elevates_or_calls_the_host()
    {
        launchers.OfferedFile = null;
        var model = Model();
        Assert.False(model.Available);
        Assert.Null(model.Preview("dispatcher", Script, [], 5));
        launchers.OfferedFile = Build("1.2.0");
        Assert.True(model.Available);
        Preview(model);
        Assert.Empty(elevation.Requests);
        Assert.Empty(calls);
    }

    [Fact]
    public void The_preview_shows_the_task_the_user_the_exact_arguments_every_file_and_the_launcher_versions()
    {
        launchers.InstalledFile = Build("1.1.0", 'b', InstallPath);
        var preview = Preview(Model());
        foreach (var shown in new[] { @"\Slipgates\dispatcher", Sid, preview.Plan.Arguments, InstallPath, Pwsh, Script, Extra, "1.1.0", "1.2.0" })
        { Assert.Contains(shown, preview.Text); }
        Assert.Equal(LauncherChange.Replace, preview.Change);
        Assert.Contains("stop until", preview.Text);
    }

    [Fact]
    public async Task Confirm_runs_one_elevated_step_and_then_mints_with_the_task_the_extra_files_and_the_shown_list()
    {
        var model = Model();
        var preview = Preview(model);
        Assert.True(await model.ConfirmAsync(preview), model.Notice);
        var request = Assert.Single(elevation.Requests);
        Assert.Equal(launchers.OfferedFile, request.Install);
        Assert.Same(preview.Plan, request.Plan);
        Assert.Equal([HostOps.ScriptConfirm, HostOps.ScriptAdd], calls.Select(c => c.Op));
        var add = calls[1].Data;
        Assert.Equal("dispatcher", add.GetProperty("name").GetString());
        Assert.Equal("c-1", add.GetProperty("confirm").GetString());
        Assert.Equal(@"\Slipgates\dispatcher", add.GetProperty("task").GetString());
        Assert.Equal([Extra], add.GetProperty("files").EnumerateArray().Select(f => f.GetString()!));
        Assert.Equal([InstallPath, Pwsh, Script, Extra], add.GetProperty("shown").EnumerateArray().Select(f => f.GetString()!));
    }

    [Fact]
    public async Task The_same_installed_launcher_is_not_swapped_and_the_task_is_still_registered()
    {
        launchers.InstalledFile = Build("1.2.0", 'a', InstallPath);
        var model = Model();
        var preview = Preview(model);
        Assert.Equal(LauncherChange.Keep, preview.Change);
        Assert.True(await model.ConfirmAsync(preview), model.Notice);
        Assert.Null(Assert.Single(elevation.Requests).Install);
    }

    [Theory]
    [InlineData("1.3.0", 'a', "newer")]
    [InlineData("1.2.0", 'b', "same version but a different file")]
    public void An_older_launcher_or_a_different_file_under_the_same_version_makes_no_preview(string installed, char hash, string says)
    {
        launchers.InstalledFile = Build(installed, hash, InstallPath);
        var model = Model();
        Assert.Null(model.Preview("dispatcher", Script, [], 5));
        Assert.Contains(says, model.Notice);
    }

    [Fact]
    public void A_launcher_whose_version_or_hash_cannot_be_read_makes_no_preview()
    {
        var model = Model();
        foreach (var (offered, installed) in new (LauncherFile, LauncherFile?)[]
        {
            (Build("1.2.0") with { Version = null }, null),
            (Build("1.2.0") with { Sha256 = null }, null),
            (Build("1.2.0"), Build("1.1.0") with { Version = null }),
            (Build("1.2.0"), Build("1.2.0") with { Sha256 = null }),
        })
        {
            (launchers.OfferedFile, launchers.InstalledFile) = (offered, installed);
            Assert.Null(model.Preview("dispatcher", Script, [], 5));
            Assert.Contains("could not be read", model.Notice);
        }
    }

    [Fact]
    public async Task A_launcher_that_changed_after_it_was_shown_starts_no_elevated_step()
    {
        var model = Model();
        var preview = Preview(model);
        launchers.OfferedFile = Build("1.2.0", 'c');
        Assert.False(await model.ConfirmAsync(preview));
        var second = Preview(model);
        launchers.InstalledFile = Build("1.0.0", 'd', InstallPath);
        Assert.False(await model.ConfirmAsync(second));
        Assert.Contains("changed since", model.Notice);
        Assert.Empty(elevation.Requests);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task One_preview_confirms_once_and_a_second_press_while_one_runs_shows_no_second_prompt()
    {
        var waiting = new TaskCompletionSource<ElevatedResult>();
        elevation.Answer = () => waiting.Task;
        var model = Model();
        var first = Preview(model);
        var other = Preview(model);
        var running = model.ConfirmAsync(first);
        Assert.False(await model.ConfirmAsync(other).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(await model.ConfirmAsync(first).WaitAsync(TimeSpan.FromSeconds(5)));
        waiting.SetResult(ElevatedResult.Done);
        Assert.True(await running);
        Assert.False(await model.ConfirmAsync(first).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Single(elevation.Requests);
    }

    [Fact]
    public async Task A_preview_this_model_did_not_make_starts_nothing()
    {
        var other = Preview(Model());
        Assert.False(await Model().ConfirmAsync(other));
        Assert.Empty(elevation.Requests);
    }

    [Theory]
    [InlineData(ElevatedResult.Cancelled, "Nothing was changed")]
    [InlineData(ElevatedResult.OlderLauncher, "newer launcher")]
    [InlineData(ElevatedResult.ChangedSinceShown, "changed since")]
    [InlineData(ElevatedResult.NotLocked, "without administrator")]
    [InlineData(ElevatedResult.TaskNotOurs, "was not made by")]
    [InlineData(ElevatedResult.Failed, "did not finish")]
    [InlineData((ElevatedResult)99, "did not finish")]
    public async Task Anything_but_done_from_the_elevated_step_mints_nothing_and_says_why(ElevatedResult result, string says)
    {
        elevation.Answer = () => Task.FromResult(result);
        var model = Model();
        Assert.False(await model.ConfirmAsync(Preview(model)));
        Assert.Contains(says, model.Notice);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task An_elevated_step_that_throws_mints_nothing()
    {
        elevation.Answer = () => throw new System.ComponentModel.Win32Exception(5);
        var model = Model();
        Assert.False(await model.ConfirmAsync(Preview(model)));
        Assert.Contains("did not finish", model.Notice);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task A_mint_the_host_refuses_after_a_launcher_swap_says_that_bound_scripts_are_stopped()
    {
        launchers.InstalledFile = Build("1.1.0", 'b', InstallPath);
        refuseAdd = "refused: the files this task pins differ from what was shown; nothing was minted";
        var model = Model();
        Assert.False(await model.ConfirmAsync(Preview(model)));
        Assert.Contains("differ from what was shown", model.Notice);
        Assert.Contains("stay stopped", model.Notice);
    }

    [Fact]
    public async Task A_host_that_is_gone_when_the_person_confirms_gets_no_prompt()
    {
        var model = Model();
        var preview = Preview(model);
        await host.DisposeAsync();
        await Wait.UntilAsync(() => !model.Available, "unavailable");
        Assert.False(await model.ConfirmAsync(preview));
        Assert.Empty(elevation.Requests);
    }

    [Fact]
    public void Every_exit_code_of_the_elevated_step_maps_to_a_result_and_an_unknown_one_is_a_failure()
    {
        foreach (var result in Enum.GetValues<ElevatedResult>()) { Assert.Equal(result, ScriptLauncherRules.FromExit((int)result)); }
        foreach (var code in new[] { -1, 7, 99, 125, int.MaxValue, int.MinValue }) { Assert.Equal(ElevatedResult.Failed, ScriptLauncherRules.FromExit(code)); }
        Assert.Equal(0, (int)ElevatedResult.Done);
    }
}
