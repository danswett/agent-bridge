using AgentBridge.Host.Core;

namespace AgentBridge.Host.Delivery.Launch;

public static class AgentEnvironment
{
    // Claude Code's switch for its grayed-out prompt suggestions; it wins over promptSuggestionEnabled
    // (https://code.claude.com/docs/en/env-vars). The host types into the box, and a screen read returns the suggestion
    // as words: the console's cell attributes have no faint bit to tell it from a draft, so delivery would wait on it.
    public const string ClaudePromptSuggestion = "CLAUDE_CODE_ENABLE_PROMPT_SUGGESTION";

    public static Dictionary<string, string?> For(string copilotHome, string claudeHome,
        string codexHome, bool? claudeConfigDirExplicit, string? path = null, Uri? homeAssistantBaseUrl = null)
    {
        var environment = new Dictionary<string, string?>
        {
            [ClaudePromptSuggestion] = "false",
            // First-run .NET otherwise persists each isolated home's tools directory into the user's PATH.
            ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "0",
        };
        var inherited = SessionSourceOptions.ForCurrentUser();
        if (!Folders.Same(copilotHome, inherited.CopilotHome)) { environment["COPILOT_HOME"] = copilotHome; }
        // Even the default path changes Claude's account file when explicitly configured.
        if (claudeConfigDirExplicit is { } explicitConfigDir) { environment["CLAUDE_CONFIG_DIR"] = explicitConfigDir ? claudeHome : null; }
        else if (!Folders.Same(claudeHome, inherited.ClaudeHome)) { environment["CLAUDE_CONFIG_DIR"] = claudeHome; }
        if (!Folders.Same(codexHome, inherited.CodexHome)) { environment["CODEX_HOME"] = codexHome; }
        if (path is not null) { environment["PATH"] = path; }
        if (homeAssistantBaseUrl is not null)
        {
            var baseUrl = homeAssistantBaseUrl.AbsoluteUri.TrimEnd('/');
            if (baseUrl.EndsWith("/api", StringComparison.Ordinal)) { baseUrl = baseUrl[..^4]; }
            environment["AGENT_HA_URL"] = baseUrl + "/api";
        }
        return environment;
    }
}
