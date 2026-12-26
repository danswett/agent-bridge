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

    public void Dispose() => Directory.Delete(folder, true);

    sealed class FakeVault : ICredentialVault
    {
        public readonly Dictionary<string, string> Saved = new(StringComparer.OrdinalIgnoreCase);
        public string? Read(string target) => Saved.GetValueOrDefault(target);
        public bool Exists(string target) => Saved.ContainsKey(target);
        // Fail: every write after the first and every delete throw, as Credential Manager might mid-rollback.
        public Exception? Fail;
        int writes;
        public void Write(string target, string value) { if (Fail is not null && ++writes > 1) { throw Fail; } Saved[target] = value; }
        public bool Delete(string target) => Fail is null ? Saved.Remove(target) : throw Fail;
    }

    Task<int> Run(params string[] args) => Run(vault, args);

    Task<int> Run(ICredentialVault? store, params string[] args) => AccountsCommands.RunAsync(["accounts", .. args], folder, store, () => secret,
        (name, token, expected) =>
        {
            checks.Add((name, token, expected));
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

    [Fact]
    public void Credential_Manager_failing_for_a_reason_other_than_none_saved_is_not_taken_as_absent()
    {
        Exception? thrown = null;
        // Read only: an empty target is refused (ERROR_INVALID_PARAMETER) before anything is looked up or written.
        if (OperatingSystem.IsWindows()) { try { new WindowsCredentialVault().Exists(""); } catch (Exception e) { thrown = e; } Assert.IsType<System.ComponentModel.Win32Exception>(thrown); }
    }

    [Fact]
    public void Saving_a_token_is_for_a_person()
    {
        Assert.True(AccountsCommands.Writes(["accounts", "set"]));
        Assert.False(AccountsCommands.Writes(["accounts", "help"]));
    }
}
