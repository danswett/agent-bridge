using AgentBridge.Host;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using Xunit;

namespace AgentBridge.Host.Tests;

// `agent-bridge-host accounts` (docs/design/agent-accounts.md slice 2b): named tokens saved by a person at the machine. The
// vault and GitHub's identity answer are fakes, so no test touches Credential Manager or the network.
public sealed class AccountsCommandsTests : IDisposable
{
    const string Value = "fake-named-pat-not-a-secret";
    readonly string folder = Directory.CreateTempSubdirectory("ab-accounts-").FullName;
    readonly FakeVault vault = new();
    readonly StringWriter output = new();
    readonly StringWriter error = new();
    readonly List<(string Name, string Token, string? Login)> checks = [];
    string? secret = Value;
    string login = "octo-work";
    string profile = "default";
    // Set: config.json's write throws this, as a locked or read-only file would, on every platform.
    Exception? configWriteFails;
    // Runs while GitHub is asked about the token: what changes at the machine meanwhile.
    Action? duringCheck;

    public void Dispose() => Directory.Delete(folder, true);

    sealed class FakeVault : ICredentialVault
    {
        public readonly Dictionary<string, string> Saved = new(StringComparer.OrdinalIgnoreCase);
        // Saved, but empty or undecodable: Read is null for these as for none saved, as WindowsCredentialStore's is.
        public readonly HashSet<string> Unreadable = new(StringComparer.OrdinalIgnoreCase);
        public string? Read(string target) => Saved.GetValueOrDefault(target);
        public bool Exists(string target) => Saved.ContainsKey(target) || Unreadable.Contains(target);
        // Fail: every write after the first and every delete throw, as Credential Manager might mid-rollback.
        public Exception? Fail;
        int writes;
        public int Writes;
        public void Write(string target, string value) { Writes++; if (Fail is not null && ++writes > 1) { throw Fail; } Saved[target] = value; }
        public bool Delete(string target) => Fail is null ? Saved.Remove(target) : throw Fail;
    }

    Task<int> Run(params string[] args) => Run(vault, args);

    Task<int> Run(ICredentialVault? store, params string[] args) => AccountsCommands.RunAsync(["accounts", .. args], folder, store, () => secret,
        (name, token, expected) =>
        {
            checks.Add((name, token, expected));
            duringCheck?.Invoke();
            return Task.FromResult(expected is { } e && !string.Equals(e, login, StringComparison.OrdinalIgnoreCase)
                ? LaunchAccount.Refuse($"token '{name}' belongs to {login}, not {e}") : LaunchAccount.Allowed(token));
        }, output, error, profile, (path, root, e) => configWriteFails is { } fail ? throw fail : ConfigCommands.Save(path, root, e));

    LaunchConfig Launch()
    {
        var (settings, problem) = HostSettings.Load(folder);
        Assert.Null(problem);
        Assert.Empty(settings.LaunchProblems);
        return settings.Launch;
    }

    void NoValueShown()
    {
        foreach (var text in new[] { output.ToString(), error.ToString(), File.Exists(Path.Combine(folder, HostSettings.FileName)) ? File.ReadAllText(Path.Combine(folder, HostSettings.FileName)) : "" })
        {
            Assert.DoesNotContain(Value, text);
        }
    }

    [Fact]
    public async Task Set_checks_the_token_then_saves_its_value_only_in_the_vault_and_its_name_login_and_note_in_config()
    {
        Assert.Equal(0, await Run("set", "work", "--agent", "copilot", "--expected-login", "octo-work", "--note", "work account"));

        Assert.Equal(Value, vault.Saved["AgentBridge/agent-token/work"]);
        Assert.Equal([new AgentToken("work", "copilot", "octo-work") { Note = "work account" }], Launch().Tokens);
        Assert.Null(Launch().Agent("copilot").Account);
        Assert.Equal([("work", Value, (string?)"octo-work")], checks);
        Assert.Contains("config set launch.agents.copilot.account", output.ToString());
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "launch.agents.copilot.account", """{"source":"token","name":"work"}"""], folder, output, error));
        Assert.Equal(new AgentAccount(false, "work"), Launch().Agent("copilot").Account);
        Assert.Equal(1, ConfigCommands.Run(["config", "set", "launch.agents.copilot.account", """{"source":"env"}"""], folder, output, error));
        NoValueShown();
    }

    [Fact]
    public async Task Set_saves_nothing_for_a_wrong_login_a_non_token_an_agent_that_takes_none_a_bad_name_or_no_credential_store()
    {
        login = "danswett";
        Assert.Equal(1, await Run("set", "work", "--agent", "copilot", "--expected-login", "octo-work"));
        Assert.Contains("belongs to danswett", error.ToString());
        secret = "not a token";
        Assert.Equal(1, await Run("set", "work", "--agent", "agency"));
        secret = Value;
        Assert.Equal(2, await Run("set", "work", "--agent", "claude"));
        Assert.Equal(2, await Run("set", "../work", "--agent", "copilot"));
        Assert.Equal(2, await Run("set", "work", "--agent", "copilot", "--expected-login"));
        Assert.Equal(2, await Run("set", "work", "--agent", "copilot", "--ntoe", "work account"));
        Assert.Equal(2, await Run("set", "work", "--agent", "copilot", "--note", "a", "--note", "b"));
        Assert.Equal(2, await Run("set", "work", "--agent", "copilot", "--agent", "agency"));
        Assert.Equal(1, await Run((ICredentialVault?)null, "set", "work", "--agent", "copilot"));
        Assert.Contains("Credential Manager", error.ToString());

        Assert.Equal([("work", Value, (string?)"octo-work")], checks);
        Assert.Empty(vault.Saved);
        Assert.False(File.Exists(Path.Combine(folder, HostSettings.FileName)));
        NoValueShown();
    }

    [Fact]
    public async Task A_name_that_differs_only_by_case_from_a_saved_one_is_refused_since_Credential_Manager_would_merge_them()
    {
        Assert.Equal(0, await Run("set", "work", "--agent", "copilot"));
        secret = "fake-other-pat";

        Assert.Equal(1, await Run("set", "Work", "--agent", "agency"));

        Assert.Equal(Value, vault.Saved["AgentBridge/agent-token/work"]);
        Assert.Equal(["work"], Launch().Tokens.Select(t => t.Name));
    }

    [Theory]
    [InlineData("login")]
    [InlineData("Default")]
    public async Task A_token_cannot_be_named_after_a_word_use_takes_as_itself(string name)
    {
        Assert.Equal(2, await Run("set", name, "--agent", "copilot"));
        Assert.Empty(vault.Saved);
    }

    // #7202 Q38 P1: a token pasted where the name goes is refused without repeating it.
    [Theory]
    [InlineData("ghp_SYNTHETIC_REVIEW_INPUT_NOT_A_REAL_CREDENTIAL")]
    [InlineData("a123456789012345678901234567890123")]
    public async Task A_token_shaped_name_is_refused_without_being_repeated(string name)
    {
        Assert.Equal(2, await Run("set", name, "--agent", "copilot"));

        Assert.Contains("looks like a token, so it is not repeated) is not a token name", error.ToString());
        Assert.DoesNotContain(name, output.ToString() + error.ToString());
        Assert.Empty(checks);
        Assert.Empty(vault.Saved);
        Assert.False(File.Exists(Path.Combine(folder, HostSettings.FileName)));
    }

    [Theory]
    [InlineData("""{"launch":{"resumeCount":-1}}""")]
    [InlineData("""{"launch":{"tokens":[{"name":42,"agent":"copilot"}]}}""")]
    [InlineData("""{"launch":{"tokens":{}}}""")]
    public async Task A_config_that_would_be_refused_leaves_a_saved_value_unreplaced_and_does_not_throw(string config)
    {
        vault.Saved["AgentBridge/agent-token/work"] = "fake-older-pat";
        File.WriteAllText(Path.Combine(folder, HostSettings.FileName), config);

        Assert.Equal(1, await Run("set", "work", "--agent", "copilot"));
        Assert.Contains("Not written", error.ToString());
        Assert.Equal("fake-older-pat", vault.Saved["AgentBridge/agent-token/work"]);
        // Q34 P2: a write then a putback would leave the older value too; it is never written at all.
        Assert.Equal(0, vault.Writes);
        Assert.Equal(config, File.ReadAllText(Path.Combine(folder, HostSettings.FileName)));
    }

    [Fact]
    public async Task A_config_json_that_cannot_be_written_puts_the_earlier_value_back_or_removes_a_new_one()
    {
        var path = Path.Combine(folder, HostSettings.FileName);
        vault.Saved["AgentBridge/agent-token/work"] = "fake-older-pat";
        File.WriteAllText(path, "{}");
        configWriteFails = new UnauthorizedAccessException("config.json is read-only");
        Assert.Equal(1, await Run("set", "work", "--agent", "copilot"));
        Assert.Equal(1, await Run("set", "fresh", "--agent", "copilot"));

        Assert.Equal(["AgentBridge/agent-token/work"], vault.Saved.Keys);
        Assert.Equal("fake-older-pat", vault.Saved["AgentBridge/agent-token/work"]);
    }

    // Copilot review (#7202): a putback that itself fails is reported, not thrown, and never claims nothing changed.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_vault_putback_that_fails_after_config_json_could_not_be_written_says_what_Credential_Manager_now_holds(bool earlier)
    {
        var path = Path.Combine(folder, HostSettings.FileName);
        if (earlier) { vault.Saved["AgentBridge/agent-token/work"] = "fake-older-pat"; }
        vault.Fail = new System.ComponentModel.Win32Exception(5);
        File.WriteAllText(path, "{}");
        configWriteFails = new UnauthorizedAccessException("config.json is read-only");
        Assert.Equal(1, await Run("set", "work", "--agent", "copilot"));

        Assert.Contains("could not be put back", error.ToString());
        Assert.DoesNotContain("nothing changed", error.ToString());
        NoValueShown();
    }

    [Fact]
    public async Task The_printed_commands_name_the_profile_the_token_was_saved_for()
    {
        profile = "other";
        Assert.Equal(0, await Run("set", "work", "--agent", "copilot"));
        Assert.Contains("config set --profile other launch.agents.copilot.account", output.ToString());
        Assert.Contains("serve --profile other", output.ToString());
    }

    // Copilot review (#7202): Read is null for a saved credential it cannot decode too, which a failed config.json write could
    // then not put back; one that is there is never replaced.
    [Fact]
    public async Task A_saved_credential_that_cannot_be_read_is_not_replaced()
    {
        vault.Unreadable.Add("AgentBridge/agent-token/work");

        Assert.Equal(1, await Run("set", "work", "--agent", "copilot"));

        Assert.Contains("cannot be read", error.ToString());
        Assert.Empty(vault.Saved);
        Assert.False(File.Exists(Path.Combine(folder, HostSettings.FileName)));
    }

    // Copilot review (#7202): a launch checks a token without expectedLogin against launch.copilotAccount, so saving does too.
    [Fact]
    public async Task Without_an_expected_login_the_token_is_checked_against_launch_copilotAccount()
    {
        File.WriteAllText(Path.Combine(folder, HostSettings.FileName), """{"launch":{"copilotAccount":"octo-work"}}""");
        login = "danswett";

        Assert.Equal(1, await Run("set", "work", "--agent", "agency"));

        Assert.Equal([("work", Value, (string?)"octo-work")], checks);
        Assert.Empty(vault.Saved);
    }

    [Fact]
    public async Task A_launch_copilotAccount_changed_while_the_token_was_checked_saves_nothing()
    {
        var path = Path.Combine(folder, HostSettings.FileName);
        File.WriteAllText(path, """{"launch":{"copilotAccount":"octo-work"}}""");
        duringCheck = () => File.WriteAllText(path, """{"launch":{"copilotAccount":"octo-other"}}""");

        Assert.Equal(1, await Run("set", "work", "--agent", "copilot"));

        Assert.Contains("launch.copilotAccount changed", error.ToString());
        Assert.Empty(vault.Saved);
    }

    // Copilot review (#7202): a padded name is invalid config (LaunchConfig.ReadTokens), not the token being set.
    [Fact]
    public async Task A_padded_token_name_in_config_is_left_for_the_config_check_to_refuse()
    {
        vault.Saved["AgentBridge/agent-token/work"] = "fake-older-pat";
        File.WriteAllText(Path.Combine(folder, HostSettings.FileName), """{"launch":{"tokens":[{"name":" work ","agent":"copilot"}]}}""");

        Assert.Equal(1, await Run("set", "work", "--agent", "copilot"));

        Assert.Contains("Not written", error.ToString());
        Assert.Equal("fake-older-pat", vault.Saved["AgentBridge/agent-token/work"]);
    }

    // Copilot review (#7202): the credential is the same for every profile, so its whole change is serialized across them.
    [Fact]
    public async Task A_set_waits_while_another_profile_changes_the_same_token()
    {
        Task<int> run;
        using (AccountsCommands.TargetLock("WORK"))
        {
            run = Task.Run(() => Run("set", "work", "--agent", "copilot"));
            Thread.Sleep(300);
            Assert.False(run.IsCompleted);
            Assert.Empty(vault.Saved);
        }
        Assert.Equal(0, await run);
        Assert.Equal(Value, vault.Saved["AgentBridge/agent-token/work"]);
    }

    // #7202 Q38/Q34 P2: the credential is shared by every logon session of this user, so the lock is too (Global\, by SID),
    // not only this session's (Local\). Case-blind, as Credential Manager's names.
    [AgentBridge.Transport.Tests.WindowsFact("Credential Manager is Windows'")]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void A_tokens_lock_spans_every_logon_session_of_this_user_only()
    {
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;

        Assert.Equal($@"Global\AgentBridge.agent-token.{sid}.WORK", AccountsCommands.TargetLockName("work"));
        Assert.Equal(AccountsCommands.TargetLockName("Work"), AccountsCommands.TargetLockName("WORK"));
    }

    // Copilot review (#7202): a trailing --profile names no profile; it is never read as the default one.
    [Fact]
    public void A_trailing_profile_with_no_name_is_refused()
    {
        Assert.Null(AccountsCommands.WithoutProfile(["accounts", "set", "work", "--agent", "copilot", "--profile"]));
        Assert.Equal(["accounts", "set", "work", "--agent", "copilot"], AccountsCommands.WithoutProfile(["accounts", "set", "work", "--profile", "other", "--agent", "copilot"]));
    }

    [Fact]
    public void Saving_a_token_is_for_a_person()
    {
        Assert.True(AccountsCommands.Writes(["accounts", "set"]));
        Assert.False(AccountsCommands.Writes(["accounts", "help"]));
    }
}
