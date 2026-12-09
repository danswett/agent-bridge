using System.Diagnostics;

namespace AgentBridge.Quality.Tests;

public sealed class RelayImageTests
{
    [Theory]
    [InlineData("\n", "2.39-0ubuntu8.13", "2.39-0ubuntu8.13", false, 0)]
    [InlineData("\n", "2.39-0ubuntu8.12", "2.39-0ubuntu8.13", false, 1)]
    [InlineData("\n", "2.39-0ubuntu8.13", "2.39-0ubuntu8.12", false, 1)]
    [InlineData("\n", "2.39-0ubuntu8.13", "2.39-0ubuntu8.13", true, 1)]
    [InlineData("\r\n", "2.39-0ubuntu8.13", "2.39-0ubuntu8.13", false, 0)]
    [InlineData("\r\n", "2.39-0ubuntu8.12", "2.39-0ubuntu8.13", false, 1)]
    [InlineData("\r\n", "2.39-0ubuntu8.13", "2.39-0ubuntu8.12", false, 1)]
    [InlineData("\r\n", "2.39-0ubuntu8.13", "2.39-0ubuntu8.13", true, 1)]
    [Trait("Category", "Process")]
    public async Task The_runtime_package_upgrade_requires_both_fixed_libraries_and_a_successful_install(
        string lineEnding, string libc6, string libcBin, bool installFails, int expected)
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var dockerfile = File.ReadAllText(Path.Combine(root, "src", "AgentBridge.Relay", "Dockerfile")).ReplaceLineEndings(lineEnding);
        var run = dockerfile.Split('\n').SkipWhile(line => !line.StartsWith("RUN apt-get", StringComparison.Ordinal))
            .TakeWhile(line => !line.StartsWith("WORKDIR", StringComparison.Ordinal));
        // Execute the real RUN chain with package-manager fakes, never the machine's package tools.
        var script = """
            declare -A installed=([apt]=2.8.3 [libapt-pkg6.0t64]=2.8.3 [libc6]=2.39-0ubuntu8.12 [libc-bin]=2.39-0ubuntu8.12)
            apt-get() {
              if [[ " $* " != *" install "* ]]; then return 0; fi
              if [[ "$INSTALL_FAILS" == 1 ]]; then return 1; fi
              for package in "$@"; do
                case "$package" in
                  apt|libapt-pkg6.0t64) installed[$package]=2.8.4ubuntu0.1 ;;
                  libc6) installed[$package]="$LIBC6" ;;
                  libc-bin) installed[$package]="$LIBC_BIN" ;;
                esac
              done
            }
            dpkg-query() { printf '%s' "${installed[${@: -1}]}"; }
            dpkg() { [[ "$(printf '%s\n' "$2" "$4" | sort -V | head -n 1)" == "$4" ]]; }
            rm() { :; }
            """ + "\n" + string.Join('\n', run).Trim()["RUN ".Length..];
        script = script.ReplaceLineEndings("\n");
        // Some Git Bash builds tolerate CRLF; require portable Bash input on every runner.
        Assert.DoesNotContain("\r", script, StringComparison.Ordinal);
        var bash = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe")
            : "/bin/bash";
        var start = new ProcessStartInfo(bash, ["-c", script])
        {
            WorkingDirectory = Path.GetTempPath(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["LIBC6"] = libc6;
        start.Environment["LIBC_BIN"] = libcBin;
        start.Environment["INSTALL_FAILS"] = installFails ? "1" : "0";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(deadline.Token); }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
        Assert.True(process.ExitCode == expected, $"exit {process.ExitCode}, expected {expected}: {await output}{await errors}");
    }
}
