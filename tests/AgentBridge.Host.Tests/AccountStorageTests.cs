using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using AgentBridge.Host;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Transport.Tests;
using Xunit;

namespace AgentBridge.Host.Tests;

// What `accounts set` (docs/design/agent-accounts.md slice 2b) stands on: Credential Manager, and a config.json check that
// writes nothing, so the token and the config change land together or not at all.
public sealed class AccountStorageTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-accounts-" + Guid.NewGuid().ToString("N"));

    public AccountStorageTests() => Directory.CreateDirectory(folder);

    public void Dispose() => Directory.Delete(folder, true);

    string ConfigPath => Path.Combine(folder, HostSettings.FileName);

    [Fact]
    public void A_per_agent_account_is_a_setting_config_set_takes()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "launch.agents.copilot.account", """{"source":"token","name":"work"}"""], folder, output, error));
        Assert.Equal("work", JsonNode.Parse(File.ReadAllText(ConfigPath))!["launch"]!["agents"]!["copilot"]!["account"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public void Check_refuses_what_serve_would_refuse_and_writes_nothing()
    {
        var error = new StringWriter();
        var root = new JsonObject { ["launch"] = new JsonObject { ["tokens"] = "not a list" } };
        Assert.Null(ConfigCommands.Check(ConfigPath, root, error));
        Assert.Contains("Not written", error.ToString());
        Assert.False(File.Exists(ConfigPath));
    }

    [Fact]
    public void Check_returns_the_text_a_save_would_write_and_writes_nothing()
    {
        var root = new JsonObject { ["launch"] = new JsonObject { ["copilotAccount"] = "octo" } };
        var text = ConfigCommands.Check(ConfigPath, root, new StringWriter());
        Assert.Equal("octo", JsonNode.Parse(text!)!["launch"]!["copilotAccount"]!.GetValue<string>());
        Assert.False(File.Exists(ConfigPath));
    }

    [WindowsFact("Credential Manager is Windows'")]
    [SupportedOSPlatform("windows")]
    public void Credential_Manager_failing_for_a_reason_other_than_none_saved_is_not_taken_as_absent()
    {
        Exception? thrown = null;
        // Read only: an empty target is refused (ERROR_INVALID_PARAMETER) before anything is looked up or written.
        try { new WindowsCredentialVault().Exists(""); } catch (Exception e) { thrown = e; }
        Assert.IsType<System.ComponentModel.Win32Exception>(thrown);
    }

    [WindowsFact("Credential Manager is Windows'")]
    [SupportedOSPlatform("windows")]
    public void A_target_with_nothing_saved_is_absent()
    {
        var vault = new WindowsCredentialVault();
        var target = "AgentBridge/test-absent/" + Guid.NewGuid().ToString("N");
        Assert.False(vault.Exists(target));
        Assert.Null(vault.Read(target));
        Assert.False(vault.Delete(target));
    }
}
