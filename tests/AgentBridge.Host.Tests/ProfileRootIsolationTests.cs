using System.Diagnostics;
using System.Text.RegularExpressions;
using AgentBridge.Host.Migration;
using Xunit;

namespace AgentBridge.Host.Tests;

// #4520: a test that runs the real host should not be able to write the machine's real profile. The
// host takes its profile root from AGENT_BRIDGE_PROFILE_ROOT when it is set (ProfileFolders.DefaultRoot);
// these tests check that a child process does, and that a relative value is refused, not replaced.
public sealed class ProfileRootIsolationTests
{
    static async Task<(int Exit, string Output, string Error)> RunAsync(ProcessStartInfo start)
    {
        start.UseShellExecute = false; start.CreateNoWindow = true;
        start.RedirectStandardOutput = true; start.RedirectStandardError = true;
        using var child = Process.Start(start)!;
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60)); }
        finally { if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); } }
        return (child.ExitCode, (await output).Trim(), (await error).Trim());
    }

    static ProcessStartInfo Child(string mode)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet");
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add(mode);
        return start;
    }

    // The read-only check made before the host is asked to write: the folder a child's config would
    // use for the default profile is under the given root. It asks Identity.DefaultRoot in a child of
    // this test assembly, not through the host's own LoadIdentity, and it binds no later start.
    static async Task AssertRootIsHonouredAsync(string root)
    {
        var start = Child("profile-root-child");
        HostProcessIsolation.Isolate(start, root);
        var (exit, output, error) = await RunAsync(start);
        Assert.True(exit == 0, error);
        Assert.Equal(Path.Combine(Path.GetFullPath(root), "default"), output);
    }

    [Fact]
    public async Task The_profile_root_variable_is_the_root_the_product_uses()
    {
        await AssertRootIsHonouredAsync(HostProcessIsolation.NewRoot("root-honoured-"));
    }

    static readonly string RelativeRoot = Path.Combine("relative", "root");

    // The read-only check for a relative root: the product's code throws instead of using any folder.
    static async Task AssertRelativeRootIsRefusedByTheProductAsync()
    {
        var start = Child("profile-root-child");
        HostProcessIsolation.Isolate(start, RelativeRoot);
        var (exit, output, error) = await RunAsync(start);
        Assert.NotEqual(0, exit);
        Assert.Empty(output);
        Assert.Contains(AgentBridge.Transport.ProfileFolders.RootRefusal, error);
    }

    [Fact]
    public async Task A_relative_root_is_refused_and_the_real_folder_is_not_used_instead()
    {
        await AssertRelativeRootIsRefusedByTheProductAsync();
    }

    // Said once, in one fixed line, before the command reads or writes a profile (#4520). The read-only
    // check goes first: if the product's rule itself stopped refusing, the host is never started.
    [Fact]
    public async Task The_host_command_line_refuses_a_relative_root_with_one_line_and_exit_2()
    {
        await AssertRelativeRootIsRefusedByTheProductAsync();
        var start = new ProcessStartInfo("dotnet");
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "agent-bridge-host.dll"));
        start.ArgumentList.Add("config");
        start.ArgumentList.Add("show");
        HostProcessIsolation.Isolate(start, RelativeRoot);
        var (exit, output, error) = await RunAsync(start);
        Assert.Equal(2, exit);
        Assert.Empty(output);
        Assert.Equal(AgentBridge.Transport.ProfileFolders.RootRefusal, error);
    }

    // migrate (Windows only) writes the hook under the profile root. With the variable unset that is
    // the very folder it used before the override existed, the real local folder's AgentBridge\bin.
    [Fact]
    public async Task Migrate_puts_its_hook_folder_under_the_profile_root_and_unset_that_is_where_it_always_was()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        // Captures the options and stops there: no migrator is made, so nothing is read or written.
        static async Task<string> HookFolderAsync(string profileRoot)
        {
            MigrationOptions? seen = null;
            var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => MigrateCommands.RunAsync(
                ["migration", "status"], profileRoot, TextWriter.Null, TextWriter.Null,
                o => { seen = o; throw new InvalidOperationException("captured"); }));
            Assert.Equal("captured", thrown.Message);
            return seen!.HookFolder;
        }
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentBridge", "bin"),
            await HookFolderAsync(AgentBridge.Transport.ProfileFolders.ResolveRoot(null)));
        var moved = HostProcessIsolation.NewRoot("migrate-root-");
        Assert.Equal(Path.Combine(moved, "bin"), await HookFolderAsync(moved));
    }

    // The guard that refuses config set inside an agent session is what stopped such writes, and a
    // test of it must still be safe the day it fails: so this does what a bypassed guard would, a
    // config set from a process that is not told it is an agent's, and checks the machine's real
    // config.json files are as they were. The read-only check comes first: if the root were not
    // honoured, the test fails there, before the host is asked to write; and the start that writes
    // must itself carry the root, or it is never run. A write that reached a real file anyway would
    // do harm: config set rewrites the whole config.json, losing its comments and formatting, adding
    // "version" if absent and overwriting a customised usage.idleIntervalSeconds; loading the
    // identity also makes the profile's folder and key if there are none.
    // Inside an agent's own process tree the host refuses (exit 4) and writes no config.json; the
    // test accepts that, and the write itself is then not exercised.
    [Fact]
    public async Task A_config_set_the_guard_does_not_refuse_writes_under_the_given_root_and_leaves_real_config_files_unchanged()
    {
        var root = HostProcessIsolation.NewRoot("config-bypass-");
        Directory.CreateDirectory(root);
        try
        {
            await AssertRootIsHonouredAsync(root);
            // A key in a file, made under this root first, so the host makes none in the TPM here.
            AgentBridge.Transport.Identity.Load("default", AgentBridge.Transport.KeyStorage.File, root);
            var before = HostProcessIsolation.RealConfigSnapshot();

            var start = new ProcessStartInfo("dotnet");
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "agent-bridge-host.dll"));
            foreach (var arg in new[] { "config", "set", "usage.idleIntervalSeconds", "900" }) { start.ArgumentList.Add(arg); }
            HostProcessIsolation.Isolate(start, root);
            start.Environment.Remove(AgentBridge.Local.AgentAncestry.SessionVariable);
            Assert.True(start.Environment.TryGetValue(HostProcessIsolation.RootVariable, out var bound) && bound == root,
                "the start that writes does not carry the root, so it is not run");
            var (exit, _, error) = await RunAsync(start);

            Assert.Equal(before, HostProcessIsolation.RealConfigSnapshot());
            var written = Directory.GetFiles(root, "config.json", SearchOption.AllDirectories);
            if (exit == 0) { Assert.Single(written); Assert.StartsWith(root, written[0], StringComparison.OrdinalIgnoreCase); }
            else { Assert.True(exit == 4 && written.Length == 0, $"exit {exit}: {error}"); }
        }
        finally { try { Directory.Delete(root, true); } catch (DirectoryNotFoundException) { } }
    }

    // A reminder with limits, not a guarantee: a text match. It reads this test project's .cs files
    // (except this one and HostProcessIsolation.cs) and fails one that has the text ProcessStartInfo,
    // has the text agent-bridge-host.dll or typeof(HostSettings).Assembly.Location (or the same for
    // AgentCredentials), and does not contain the text "HostProcessIsolation.Isolate(". So a
    // commented-out call, or that text in a string, passes. It also misses a host started any other
    // way (the .exe, another type, the entry point), a second start left unisolated in a file that
    // has the text once, and every other test project.
    [Fact]
    public void A_host_test_file_that_names_the_host_in_a_known_way_contains_the_isolation_call_text()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AgentBridge.slnx"))) { root = Path.GetDirectoryName(root)!; }
        var runsHost = new Regex(@"agent-bridge-host\.dll|typeof\((HostSettings|AgentCredentials)\)\.Assembly\.Location", RegexOptions.CultureInvariant);
        var unisolated = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "tests", "AgentBridge.Host.Tests"), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || Path.GetFileName(file) is nameof(ProfileRootIsolationTests) + ".cs" or "HostProcessIsolation.cs") { continue; }
            var code = File.ReadAllText(file);
            if (code.Contains("ProcessStartInfo", StringComparison.Ordinal) && runsHost.IsMatch(code)
                && !code.Contains("HostProcessIsolation.Isolate(", StringComparison.Ordinal))
            {
                unisolated.Add(Path.GetRelativePath(root, file));
            }
        }
        Assert.Empty(unisolated);
    }
}
