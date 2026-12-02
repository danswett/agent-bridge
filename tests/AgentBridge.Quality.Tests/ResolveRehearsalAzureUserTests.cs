using System.Diagnostics;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality.Tests;

// The rehearsal is run by agents, so the expected az sign-in defaults to the account az is already signed in as; the
// AGENT_BRIDGE_REHEARSAL_AZURE_USER variable is only an optional override. A fake az stands in: no real az, no subscription.
public class ResolveRehearsalAzureUserTests
{
    const string FakeAccount = "rehearsal-agent@example.com";
    const string FakeSubscription = "00000000-0000-0000-0000-000000000001";

    static (int Exit, string Out) Run(string? overrideUser, string? signedInAs, bool azMissing = false, string? subscriptionAccount = null, string? azureConfigDir = null)
    {
        var dir = Directory.CreateTempSubdirectory("fake-az").FullName;
        try
        {
            var windows = OperatingSystem.IsWindows();
            var fake = Path.Combine(dir, windows ? "az.cmd" : "az");
            if (!azMissing)
            {
                File.WriteAllText(fake, windows
                    ? "@echo off\r\n" +
                      "if \"%FAKE_AZ_SUBSCRIPTION_USER%\"==\"\" goto default\r\n" +
                      "if not \"%*\"==\"account show --subscription %FAKE_AZ_SUBSCRIPTION% --query user.name -o tsv\" goto default\r\n" +
                      "echo %FAKE_AZ_SUBSCRIPTION_USER%\r\nexit /b 0\r\n" +
                      ":default\r\nif \"%FAKE_AZ_USER%\"==\"\" exit /b 1\r\necho %FAKE_AZ_USER%\r\n"
                    : "#!/bin/sh\n" +
                      "if [ -n \"$FAKE_AZ_SUBSCRIPTION_USER\" ] && [ \"$*\" = \"account show --subscription $FAKE_AZ_SUBSCRIPTION --query user.name -o tsv\" ]; then\n" +
                      "echo \"$FAKE_AZ_SUBSCRIPTION_USER\"\nexit 0\nfi\n" +
                      "[ -n \"$FAKE_AZ_USER\" ] || exit 1\necho \"$FAKE_AZ_USER\"\n");
                if (!windows) { File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
            }
            var script = Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "build", "resolve-rehearsal-azure-user.ps1");
            // Capture the exception message before ConciseView inserts continuation bars into wrapped lines.
            var start = new ProcessStartInfo("pwsh", ["-NoProfile", "-Command",
                "try { & $env:REHEARSAL_TEST_SCRIPT -Subscription $env:FAKE_AZ_SUBSCRIPTION -AzureConfigDir $env:REHEARSAL_TEST_PROFILE } " +
                "catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }"]) { RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment["REHEARSAL_TEST_SCRIPT"] = script;
            start.Environment["REHEARSAL_TEST_PROFILE"] = azureConfigDir ?? dir;
            start.Environment["PATH"] = dir;
            start.Environment.Remove("AGENT_BRIDGE_REHEARSAL_AZURE_USER");
            start.Environment.Remove("FAKE_AZ_USER");
            start.Environment.Remove("FAKE_AZ_SUBSCRIPTION_USER");
            start.Environment["FAKE_AZ_SUBSCRIPTION"] = FakeSubscription;
            if (overrideUser is not null) { start.Environment["AGENT_BRIDGE_REHEARSAL_AZURE_USER"] = overrideUser; }
            if (signedInAs is not null) { start.Environment["FAKE_AZ_USER"] = signedInAs; }
            if (subscriptionAccount is not null) { start.Environment["FAKE_AZ_SUBSCRIPTION_USER"] = subscriptionAccount; }
            using var p = Process.Start(start)!;
            var text = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit();
            // Ignore host-output whitespace and colour.
            text = Regex.Replace(Regex.Replace(text, @"\[[0-9;]*m", ""), @"\s+", " ");
            return (p.ExitCode, text);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Defaults_to_the_account_az_is_signed_in_as_and_says_which()
    {
        var (exit, text) = Run(null, FakeAccount);
        Assert.Equal(0, exit);
        Assert.Contains($"Rehearsal az account: {FakeAccount}", text);
    }

    [Fact]
    public void Returns_the_requested_subscriptions_account_not_the_default_subscriptions_account()
    {
        const string account = "subscription-agent@example.com";
        var (exit, text) = Run(null, FakeAccount, subscriptionAccount: account);
        Assert.Equal(0, exit);
        Assert.Contains($"Rehearsal az account: {account}", text);
        Assert.EndsWith(account, text.Trim());
        Assert.DoesNotContain(FakeAccount, text);
    }

    [Fact]
    public void The_override_variable_wins_over_the_az_account()
    {
        var (exit, text) = Run("pinned-account@example.com", FakeAccount);
        Assert.Equal(0, exit);
        Assert.Contains("pinned-account@example.com", text);
        Assert.DoesNotContain(FakeAccount, text);
    }

    [Fact]
    public void No_az_sign_in_and_no_override_stops_with_a_plain_message()
    {
        var (exit, text) = Run(null, null);
        Assert.NotEqual(0, exit);
        Assert.Contains("az is not signed in", text);
        Assert.Contains("Nothing was started or stopped", text);
    }

    [Fact]
    public void Missing_az_and_no_override_stops_with_a_plain_message()
    {
        var (exit, text) = Run(null, null, azMissing: true);
        Assert.NotEqual(0, exit);
        Assert.Contains("az is not signed in", text);
        Assert.Contains("Nothing was started or stopped", text);
        Assert.DoesNotContain("LASTEXITCODE", text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_sign_in_with_a_long_profile_path_still_has_the_complete_stop_message(bool azMissing)
    {
        var profile = Path.Combine(Path.GetPathRoot(Path.GetTempPath())!, new string('p', 60));
        var (exit, text) = Run(null, null, azMissing: azMissing, azureConfigDir: profile);
        Assert.NotEqual(0, exit);
        Assert.Contains("az is not signed in", text);
        Assert.Contains("Nothing was started or stopped", text);
    }
}
