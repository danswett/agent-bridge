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
    const string EnvValue = "fake-env-pat-not-a-secret";
    // A profile folder under a root of its own: a token is the user's, so remove reads the other profiles beside it.
    readonly string folder = Directory.CreateDirectory(Path.Combine(Directory.CreateTempSubdirectory("ab-accounts-").FullName, "default")).FullName;
    readonly FakeVault vault = new();
    readonly StringWriter output = new();
    readonly StringWriter error = new();
    readonly List<(string Name, string Token, string? Login)> checks = [];
    string? secret = Value;
    string? userToken;
    string login = "octo-work";
    Action? during;
    string? profileRoot;
    string profile = "default";
    // Set: config.json's write throws this, as a locked or read-only file would, on every platform.
    Exception? configWriteFails;

    public void Dispose() => Directory.Delete(Path.GetDirectoryName(folder)!, true);

    sealed class FakeVault : ICredentialVault
    {
        public readonly Dictionary<string, string> Saved = new(StringComparer.OrdinalIgnoreCase);
        // Saved, but empty or undecodable: Read is null for these as for none saved, as WindowsCredentialStore's is.
        public readonly HashSet<string> Unreadable = new(StringComparer.OrdinalIgnoreCase);
        // As Credential Manager's reader: a saved value that does not look like a token reads as none.
        public string? Read(string target) => Saved.GetValueOrDefault(target) is { } v && CopilotCredentials.LooksLikeToken(v) ? v : null;
        public bool Exists(string target) => Saved.ContainsKey(target) || Unreadable.Contains(target);
        // Fail: every write after the first and every delete throw, as Credential Manager might mid-rollback.
        public Exception? Fail;
        int writes;
        public void Write(string target, string value) { if (Fail is not null && ++writes > 1) { throw Fail; } Saved[target] = value; }
        public bool Delete(string target) => Fail is null ? Saved.Remove(target) : throw Fail;
    }

    Task<int> Run(params string[] args) => Run(vault, args);

    Task<int> Run(ICredentialVault? store, params string[] args) => AccountsCommands.RunAsync(["accounts", .. args], folder, store, () => secret, () => userToken,
        (name, token, expected) =>
        {
            checks.Add((name, token, expected));
            during?.Invoke();
            return Task.FromResult(expected is { } e && !string.Equals(e, login, StringComparison.OrdinalIgnoreCase)
                ? LaunchAccount.Refuse($"token '{name}' belongs to {login}, not {e}") : LaunchAccount.Allowed(token));
        }, output, error, profileRoot ?? Path.GetDirectoryName(folder), profile, (path, root, e) => configWriteFails is { } fail ? throw fail : ConfigCommands.Save(path, root, e));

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
            Assert.DoesNotContain(EnvValue, text);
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
        Assert.Contains("accounts use copilot work", output.ToString());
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

    [Fact]
    public async Task Removing_a_token_in_use_under_another_case_is_refused_since_it_is_the_same_credential()
    {
        Assert.Equal(0, await Run("set", "work", "--agent", "copilot"));
        Assert.Equal(0, await Run("use", "copilot", "work"));

        Assert.Equal(1, await Run("remove", "Work"));

        Assert.True(vault.Exists("AgentBridge/agent-token/work"));
        Assert.Equal(["work"], Launch().Tokens.Select(t => t.Name));

        // Hand-edited, as serve reads it: trimmed.
        File.WriteAllText(Path.Combine(folder, HostSettings.FileName), """{"launch":{"tokens":[{"name":"work","agent":"copilot"}],"agents":{"agency":{"account":{"source":"token","name":" work "}}}}}""");
        Assert.Equal(1, await Run("remove", "work"));
        Assert.True(vault.Exists("AgentBridge/agent-token/work"));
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

    // The same for every other place a pasted token could land: remove's and use's name, import-env's name, and the agent.
    [Theory]
    [InlineData("ghp_SYNTHETIC_REVIEW_INPUT_NOT_A_REAL_CREDENTIAL")]
    [InlineData("a123456789012345678901234567890123")]
    public async Task A_token_pasted_into_any_accounts_argument_is_refused_without_being_repeated(string pasted)
    {
        Assert.Equal(2, await Run("remove", pasted));
        Assert.Equal(2, await Run("use", "copilot", pasted));
        Assert.Equal(2, await Run("import-env", pasted));
        Assert.Equal(2, await Run("use", pasted, "login"));
        Assert.Equal(2, await Run("set", "work", "--agent", pasted));

        Assert.DoesNotContain(pasted, output.ToString() + error.ToString());
        Assert.Empty(checks);
        Assert.Empty(vault.Saved);
        Assert.False(File.Exists(Path.Combine(folder, HostSettings.FileName)));
    }

    // #7203 Q38: only what could be a token is withheld; an ordinary mistake is still named.
    [Fact]
    public async Task An_ordinary_unknown_agent_is_named_in_its_refusal()
    {
        Assert.Equal(2, await Run("use", "not-an-agent", "login"));
        Assert.Equal(2, await Run("set", "work", "--agent", "not-an-agent"));

        Assert.Equal(2, error.ToString().Split("'not-an-agent' is not an agent").Length - 1);
        Assert.Empty(checks);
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

    // Quality P3 (#7202): a saved value this host cannot read back could not be put back, so it is never replaced.
    [Fact]
    public async Task Set_leaves_a_saved_value_it_cannot_read_back_alone()
    {
        vault.Saved["AgentBridge/agent-token/work"] = "not a token value";
        configWriteFails = new UnauthorizedAccessException("config.json is read-only");

        Assert.Equal(1, await Run("set", "work", "--agent", "copilot"));

        Assert.Equal("not a token value", vault.Saved["AgentBridge/agent-token/work"]);
        Assert.Contains("cannot be read as a token, so it is not replaced; remove it first", error.ToString());
        NoValueShown();
    }
    [Fact]
    public async Task The_printed_commands_name_the_profile_the_token_was_saved_for()
    {
        profile = "other";
        Assert.Equal(0, await Run("set", "work", "--agent", "copilot"));
        Assert.Contains("accounts use copilot work --profile other", output.ToString());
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
        during = () => File.WriteAllText(path, """{"launch":{"copilotAccount":"octo-other"}}""");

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

    // Copilot review (#7202): a trailing --profile names no profile; it is never read as the default one.
    [Fact]
    public void A_trailing_profile_with_no_name_is_refused()
    {
        Assert.Null(AccountsCommands.WithoutProfile(["accounts", "set", "work", "--agent", "copilot", "--profile"]));
        Assert.Equal(["accounts", "set", "work", "--agent", "copilot"], AccountsCommands.WithoutProfile(["accounts", "set", "work", "--profile", "other", "--agent", "copilot"]));
    }

    [Fact]
    public async Task Use_sets_and_clears_each_agents_source_and_refuses_a_token_for_Claude_or_one_not_listed()
    {
        Assert.Equal(0, await Run("set", "work", "--agent", "copilot"));

        Assert.Equal(0, await Run("use", "agency", "work"));
        Assert.Equal(0, await Run("use", "copilot", "login"));
        Assert.Equal(2, await Run("use", "claude", "work"));
        Assert.Equal(1, await Run("use", "copilot", "nope"));
        Assert.Equal(2, await Run("use", "gemini", "login"));

        Assert.Equal(new AgentAccount(false, "work"), Launch().Agent("agency").Account);
        Assert.Equal(AgentAccount.StoredLogin, Launch().Agent("copilot").Account);
        Assert.Null(Launch().Agent("claude").Account);
        Assert.Equal(0, await Run("use", "copilot", "default"));
        Assert.Null(Launch().Agent("copilot").Account);
    }

    [Fact]
    public async Task Remove_refuses_a_token_in_use_and_otherwise_deletes_both_the_value_and_the_name()
    {
        Assert.Equal(0, await Run("set", "work", "--agent", "copilot"));
        Assert.Equal(0, await Run("use", "copilot", "work"));

        Assert.Equal(1, await Run("remove", "work"));
        Assert.Contains("in use by copilot", error.ToString());
        Assert.True(vault.Exists("AgentBridge/agent-token/work"));

        Assert.Equal(0, await Run("use", "copilot", "default"));
        Assert.Equal(0, await Run("remove", "work"));
        Assert.Empty(vault.Saved);
        Assert.Empty(Launch().Tokens);
        Assert.Equal(1, await Run("remove", "work"));
    }

    // #8449 (#7203 CCR): AgentBridge/agent-token/<name> is one credential for every profile of the user. Removing it
    // unlinks this profile only, and deletes the value once no other profile lists or launches with it.
    [Fact]
    public async Task Remove_keeps_the_value_another_profile_still_uses()
    {
        Assert.Equal(0, await Run("set", "work", "--agent", "copilot"));
        var other = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(folder)!, "fleet")).FullName;
        File.WriteAllText(Path.Combine(other, HostSettings.FileName), """{"launch":{"agents":{"agency":{"account":{"source":"token","name":"Work"}}}}}""");

        Assert.Equal(0, await Run("remove", "work"));

        Assert.Contains("still used by profile 'fleet'", output.ToString());
        Assert.Empty(Launch().Tokens);
        Assert.True(vault.Exists("AgentBridge/agent-token/work"));
        Assert.Equal(1, await Run("remove", "work"));
        Assert.Contains("not listed in this profile; still used by profile 'fleet'", error.ToString());
    }

    [Fact]
    public async Task Remove_deletes_the_value_no_other_profile_uses_and_counts_an_unreadable_one_as_using_it()
    {
        Assert.Equal(0, await Run("set", "work", "--agent", "copilot"));
        Assert.Equal(0, await Run("set", "spare", "--agent", "copilot"));
        var other = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(folder)!, "fleet")).FullName;
        File.WriteAllText(Path.Combine(other, HostSettings.FileName), """{"launch":{"tokens":[{"name":"spare","agent":"copilot"}]}}""");
        Assert.Equal(0, await Run("remove", "work"));
        Assert.False(vault.Exists("AgentBridge/agent-token/work"));

        // A duplicate name is not a JsonException: JsonNode throws ArgumentException for it.
        File.WriteAllText(Path.Combine(other, HostSettings.FileName), """{"launch":{},"launch":{}}""");
        Assert.Equal(0, await Run("remove", "spare"));
        Assert.Contains("'fleet' (its config.json could not be read)", output.ToString());
        Assert.True(vault.Exists("AgentBridge/agent-token/spare"));
    }

    // A sibling whose use cannot be known keeps the value: a folder where its config.json would be, a shape serve does not read,
    // or a duplicate name inside launch (JsonNode throws for it only when that object is read).
    [Theory]
    [InlineData(null)]
    [InlineData("""{"launch":[]}""")]
    [InlineData("""{"launch":{"tokens":{"name":"work"}}}""")]
    [InlineData("""{"launch":{"tokens":["work"]}}""")]
    [InlineData("""{"launch":{"tokens":[{"name":1}]}}""")]
    [InlineData("""{"launch":{"agents":["agency"]}}""")]
    [InlineData("""{"launch":{"agents":{"agency":"work"}}}""")]
    [InlineData("""{"launch":{"agents":{"agency":{"account":"work"}}}}""")]
    [InlineData("""{"launch":{"tokens":[],"tokens":[]}}""")]
    // Q2: shapes serve rejects (it turns launching off) are unknown even when the names they carry are another token's.
    [InlineData("""{"launch":{"tokens":[{"name":"spare","agent":42}]}}""")]
    [InlineData("""{"launch":{"agents":{"agency":{"account":{"source":"token"}}}}}""")]
    // A file serve refuses whole (a newer schema, a version it cannot read) is unknown even when its launch section is empty.
    [InlineData("""{"version":2,"launch":{}}""")]
    [InlineData("""{"version":"one","launch":{}}""")]
    public async Task Remove_keeps_the_value_while_a_sibling_profile_use_cannot_be_known(string? json)
    {
        Assert.Equal(0, await Run("set", "work", "--agent", "copilot"));
        var other = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(folder)!, "fleet")).FullName;
        if (json is null) { Directory.CreateDirectory(Path.Combine(other, HostSettings.FileName)); }
        else { File.WriteAllText(Path.Combine(other, HostSettings.FileName), json); }

        Assert.Equal(0, await Run("remove", "work"));

        Assert.Contains("'fleet' (its config.json could not be read)", output.ToString());
        Assert.True(vault.Exists("AgentBridge/agent-token/work"));
    }

    // Q2: a config.json that is a link is not the plain file serve reads, so its use is unknown.
    [Fact]
    public async Task Remove_keeps_the_value_while_a_sibling_config_is_a_link()
    {
        Assert.Equal(0, await Run("set", "work", "--agent", "copilot"));
        var other = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(folder)!, "fleet")).FullName;
        var target = Path.Combine(other, "elsewhere.json");
        File.WriteAllText(target, """{"launch":{}}""");
        try { File.CreateSymbolicLink(Path.Combine(other, HostSettings.FileName), target); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { return; } // links need a privilege this machine may lack

        Assert.Equal(0, await Run("remove", "work"));

        Assert.Contains("'fleet' (its config.json could not be read)", output.ToString());
        Assert.True(vault.Exists("AgentBridge/agent-token/work"));
    }

    [Fact]
    public async Task List_shows_names_saved_state_and_sources_and_offers_the_user_level_token_only_while_Copilot_still_reads_it()
    {
        userToken = EnvValue;
        Assert.Equal(0, await Run("set", "work", "--agent", "agency", "--expected-login", "octo-work"));
        vault.Saved.Clear();

        Assert.Equal(0, await Run("list"));
        var listed = output.ToString();
        Assert.Contains("work\tagency\tas octo-work\tnot saved", listed);
        Assert.Contains("copilot: COPILOT_GITHUB_TOKEN from your user environment (default)", listed);
        Assert.Contains("agency: COPILOT_GITHUB_TOKEN from your user environment (default)", listed);
        Assert.Contains("accounts import-env", listed);

        output.GetStringBuilder().Clear();
        Assert.Equal(0, await Run("use", "copilot", "login"));
        Assert.Equal(0, await Run("list"));
        Assert.DoesNotContain("import-env", output.ToString());
        NoValueShown();
    }

    [Fact]
    public async Task Import_env_saves_the_user_level_token_checked_against_launch_copilotAccount_and_with_use_makes_Copilot_launch_with_it()
    {
        Assert.Equal(1, await Run("import-env", "personal"));
        Assert.Contains("not set", error.ToString());
        userToken = EnvValue;
        File.WriteAllText(Path.Combine(folder, HostSettings.FileName), """{"version":1,"launch":{"copilotAccount":"octo-work"}}""");

        Assert.Equal(0, await Run("import-env", "personal", "--use"));

        Assert.Equal(EnvValue, vault.Saved["AgentBridge/agent-token/personal"]);
        Assert.Equal([("personal", EnvValue, (string?)"octo-work")], checks);
        Assert.Equal(new AgentAccount(false, "personal"), Launch().Agent("copilot").Account);
        Assert.Equal("copilot", Assert.Single(Launch().Tokens).Agent);
        Assert.Contains("unchanged", output.ToString());
        NoValueShown();
    }

    [Fact]
    public async Task Import_env_refuses_a_config_serve_would_not_read_or_a_copilotAccount_changed_while_GitHub_answered()
    {
        userToken = EnvValue;
        var config = Path.Combine(folder, HostSettings.FileName);
        var malformed = """{"version":1,"launch":{"copilotAccount":"octo-work","agents":{"copilot":{"account":{"source":"env"}}}}}""";
        File.WriteAllText(config, malformed);
        Assert.Equal(1, await Run("import-env", "personal", "--use"));
        Assert.Empty(checks);
        Assert.Equal(malformed, File.ReadAllText(config));

        File.WriteAllText(config, """{"version":1,"launch":{"copilotAccount":"octo-work"}}""");
        during = () => File.WriteAllText(config, """{"version":1,"launch":{"copilotAccount":"octo-home"}}""");
        Assert.Equal(1, await Run("import-env", "personal", "--use"));
        Assert.Contains("changed while", error.ToString());
        Assert.Empty(vault.Saved);
        Assert.Equal("octo-home", Launch().CopilotAccount);
        Assert.Empty(Launch().Tokens);
    }

    [Fact]
    public async Task Remove_keeps_the_shared_value_while_another_profile_lists_uses_or_may_use_the_name()
    {
        profileRoot = Directory.CreateTempSubdirectory("ab-profiles-").FullName;
        try
        {
            var other = Path.Combine(Directory.CreateDirectory(Path.Combine(profileRoot, "scratch")).FullName, HostSettings.FileName);
            foreach (var config in new[] { """{"launch":{"tokens":[{"name":"work","agent":"copilot"}]}}""",
                """{"launch":{"agents":{"agency":{"account":{"source":"token","name":"Work"}}}}}""", "{" })
            {
                File.WriteAllText(other, config);
                Assert.Equal(0, await Run("set", "work", "--agent", "copilot"));
                Assert.Equal(0, await Run("remove", "work"));
                Assert.Contains("still used by profile 'scratch'", output.ToString());
                Assert.True(vault.Exists("AgentBridge/agent-token/work"));
                Assert.Empty(Launch().Tokens);
                Assert.Equal(config, File.ReadAllText(other));
            }
            File.WriteAllText(other, """{"launch":{"tokens":[{"name":"home","agent":"copilot"}]}}""");
            Assert.Equal(0, await Run("set", "work", "--agent", "copilot"));
            Assert.Equal(0, await Run("remove", "work"));
            Assert.Empty(vault.Saved);
        }
        finally { Directory.Delete(profileRoot, true); }
    }

    [Fact]
    public void Every_change_is_for_a_person_and_listing_is_not()
    {
        foreach (var verb in new[] { "set", "remove", "use", "import-env" }) { Assert.True(AccountsCommands.Writes(["accounts", verb]), verb); }
        Assert.False(AccountsCommands.Writes(["accounts", "list"]));
    }
}
