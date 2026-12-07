using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Fake = AgentBridge.FakeGit.FakeGit;

namespace AgentBridge.Quality.Tests;

[CollectionDefinition("gh process environment", DisableParallelization = true)]
public sealed class GhCliProcessCollection { }

[Collection("gh process environment")]
public sealed class GhCliProcessTests
{
    const string ApiPath = "repos/offline/fixture";
    const string Output = "HTTP/2 200\n\nfixture stdout\n";
    const string Error = "fixture stderr\n";

    [Fact, Trait("Category", "Process")]
    public void Rest_headers_times_out_and_terminates_the_blocking_gh_process()
    {
        using var shim = new GhProcessFixture(block: true);
        var timeout = TimeSpan.FromSeconds(5);
        var elapsed = Stopwatch.StartNew();

        var error = Record.Exception(() => new GhCli().RestHeaders(ApiPath, null, timeout));

        elapsed.Stop();
        Assert.IsType<TimeoutException>(error);
        Assert.InRange(elapsed.Elapsed, timeout - TimeSpan.FromMilliseconds(100), timeout + TimeSpan.FromSeconds(5));
        Assert.True(File.Exists(shim.ChildFile), "The shim did not finish starting before the timeout; termination is unverified.");
        using var child = shim.FindChild();
        Assert.Null(child);
        Assert.False(File.Exists(shim.Completed), "The blocking shim completed instead of being terminated.");
    }

    [Fact, Trait("Category", "Process")]
    public void Untimed_completion_preserves_exit_code_stdout_and_stderr_and_returns_headers()
    {
        using var shim = new GhProcessFixture(block: false);

        var result = GhCli.RunProcess(["api", "-i", ApiPath], null);

        Assert.Equal((23, Output, Error), result);
        Assert.True(File.Exists(shim.Completed));
        File.Delete(shim.Completed);
        Assert.Equal(Output, new GhCli().RestHeaders(ApiPath, null));
        Assert.True(File.Exists(shim.Completed));
    }

    [Fact]
    public async Task Cleanup_waits_for_a_transient_executable_file_lock()
    {
        var shim = new GhProcessFixture(block: false);
        var folder = Path.GetDirectoryName(shim.ChildFile)!;
        using var held = new FileStream(shim.Executable, FileMode.Open, FileAccess.Read, FileShare.Read);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = Task.Run(() => { started.SetResult(); shim.Dispose(); });
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (OperatingSystem.IsWindows())
                Assert.NotSame(cleanup, await Task.WhenAny(cleanup, Task.Delay(250)));
        }
        finally
        {
            held.Dispose();
            try { await cleanup; }
            finally { if (Directory.Exists(folder)) Fixture.Delete(folder); }
        }
        Assert.False(Directory.Exists(folder));
    }

    sealed class GhProcessFixture : IDisposable
    {
        readonly string folder = Fixture.ScratchFolder();
        readonly string currentDirectory = Environment.CurrentDirectory;
        readonly Dictionary<string, string?> environment = [];
        public string Completed => Path.Combine(folder, "completed");
        public string ChildFile => Path.Combine(folder, "child");
        public string Executable => Path.Combine(folder, OperatingSystem.IsWindows() ? "gh.exe" : "gh");

        public GhProcessFixture(bool block)
        {
            try
            {
                var source = Path.GetDirectoryName(typeof(Fake).Assembly.Location)!;
                var executable = OperatingSystem.IsWindows() ? ".exe" : "";
                foreach (var suffix in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
                    File.Copy(Path.Combine(source, "AgentBridge.FakeGit" + suffix), Path.Combine(folder, "AgentBridge.FakeGit" + suffix));
                File.Copy(Path.Combine(source, "AgentBridge.FakeGit" + executable), Executable);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(Executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

                Set("PATH", folder);
                Set("GH_CONFIG_DIR", folder);
                Set("GH_TOKEN", null);
                Set("GITHUB_TOKEN", null);
                Set("MERGE_RULE_POST_TOKEN", null);
                Set("FAKE_GH_ROOT", folder);
                Set("FAKE_GH_BLOCK", block ? "1" : "0");
                Environment.CurrentDirectory = folder;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        void Set(string name, string? value)
        {
            environment.Add(name, Environment.GetEnvironmentVariable(name));
            Environment.SetEnvironmentVariable(name, value);
        }

        public Process? FindChild()
        {
            Process child;
            try { child = Process.GetProcessById(int.Parse(File.ReadAllText(ChildFile), CultureInfo.InvariantCulture)); }
            catch (ArgumentException) { return null; }
            try
            {
                // Kill is asynchronous; an exiting process can lose its main module before exit is observed.
                if (child.WaitForExit(5000)) { child.Dispose(); return null; }
                if (string.Equals(child.MainModule?.FileName, Executable,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    return child;
            }
            catch (Exception error) when ((error is InvalidOperationException or Win32Exception) && child.HasExited)
            {
                child.Dispose();
                return null;
            }
            child.Dispose();
            throw new InvalidOperationException("The PID does not name this fixture's executable; refusing to terminate it.");
        }

        void DeleteExecutable()
        {
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                try { File.Delete(Executable); return; }
                // Windows can retain an executable image briefly after the process exits.
                catch (Exception error) when (OperatingSystem.IsWindows() &&
                    (error is IOException or UnauthorizedAccessException) && elapsed.Elapsed < TimeSpan.FromSeconds(5))
                {
                    Thread.Sleep(25);
                }
            }
        }

        public void Dispose()
        {
            try
            {
                if (File.Exists(ChildFile))
                {
                    using var child = FindChild();
                    if (child is not null && !child.HasExited)
                    {
                        child.Kill(entireProcessTree: true);
                        if (!child.WaitForExit(5000))
                            throw new TimeoutException("The gh fixture child did not exit during cleanup.");
                    }
                }
            }
            finally
            {
                Environment.CurrentDirectory = currentDirectory;
                foreach (var (name, value) in environment)
                    Environment.SetEnvironmentVariable(name, value);
                DeleteExecutable();
                Fixture.Delete(folder);
            }
        }
    }
}
