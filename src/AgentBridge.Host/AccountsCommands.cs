using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;

namespace AgentBridge.Host;

// Named launch tokens and each agent's account source, at the machine (docs/design/agent-accounts.md, docs/host-config.md):
//
//   agent-bridge-host accounts set <name> --agent copilot|agency [--expected-login <login>] [--note <text>]
//
// A value is typed masked or piped in, never taken as an argument (the shell's history, the process list), and never
// printed: config.json holds names only, the value is this user's Windows generic credential AgentBridge/agent-token/<name>.
// Phase 1: only Copilot and Agency (which runs the Copilot CLI) take a token; Claude and Codex are login-only (Eng ruling Q3).
public static class AccountsCommands
{
    static readonly string[] TokenAgents = ["copilot", "agency"];

    // Whether these arguments change anything, rather than only list: for a person only (Program's Refused).
    public static bool Writes(IReadOnlyList<string> args) => args.ElementAtOrDefault(1) is "set";

    // vault: null off Windows. readSecret: the masked prompt or a piped line.
    // check: GitHub's answer for a token (name, value, expectedLogin), the launch's own identity check, before it is saved.
    // saveConfig: writes config.json (ConfigCommands.Save); tests hand in one that fails, the same on every platform (Copilot review, #7202).
    public static async Task<int> RunAsync(IReadOnlyList<string> args, string folder, ICredentialVault? vault, Func<string?> readSecret,
        Func<string, string, string?, Task<LaunchAccount>> check, TextWriter output, TextWriter error, string profile = "default",
        Func<string, JsonObject, TextWriter, bool>? saveConfig = null)
    {
        var path = Path.Combine(folder, HostSettings.FileName);
        try
        {
            switch (args.ElementAtOrDefault(1))
            {
                case "set" when args.Count >= 3 && Options(args) is { } options:
                    {
                        if (options.GetValueOrDefault("--agent") is not { } agent) { return Usage(error); }
                        if (Ready(args[2], agent, vault, error) is { } refused) { return refused; }
                        error.Write($"Token for '{args[2]}' (masked; or pipe it in): ");
                        var value = readSecret()?.Trim();
                        if (string.IsNullOrEmpty(value)) { error.WriteLine("Nothing was entered; nothing changed."); return 1; }
                        return await Save(path, vault!, args[2], agent, options.GetValueOrDefault("--expected-login"), options.GetValueOrDefault("--note"), value, check, output, error, profile, saveConfig ?? ((path, root, error) => ConfigCommands.Save(path, root, error)));
                    }
                default:
                    return Usage(error);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            error.WriteLine($"{path}: {e.Message}");
            return 1;
        }
    }

    static int Usage(TextWriter error)
    {
        error.WriteLine("usage: agent-bridge-host accounts set <name> --agent copilot|agency [--expected-login <login>] [--note <text>]   [--profile <name>]");
        return 2;
    }

    // After the name, only known options, each once and with a value; anything else is usage, before a token is read.
    static Dictionary<string, string>? Options(IReadOnlyList<string> args)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 3; i < args.Count; i += 2) { if (args[i] is not ("--agent" or "--expected-login" or "--note") || i + 1 >= args.Count || !options.TryAdd(args[i], args[i + 1])) { return null; } }
        return options;
    }

    static int? Ready(string name, string agent, ICredentialVault? vault, TextWriter error)
    {
        if (!AgentToken.IsName(name)) { error.WriteLine($"{Shown(name)} is not a token name: 1-64 of A-Za-z0-9 . _ -, starting with a letter or digit."); return 2; }
        if (Reserved(name)) { error.WriteLine($"'{name}' is kept for an account source of its own (login, default); choose another token name."); return 2; }
        if (!TokenAgents.Contains(agent))
        {
            error.WriteLine($"Only copilot and agency take a token in this release; {agent} uses its own sign-in.");
            return 2;
        }
        if (vault is null) { error.WriteLine("Named tokens need Windows' Credential Manager, which this machine does not have; nothing changed."); return 1; }
        return null;
    }

    static async Task<int> Save(string path, ICredentialVault vault, string name, string agent, string? expectedLogin, string? note, string value,
        Func<string, string, string?, Task<LaunchAccount>> check, TextWriter output, TextWriter error, string profile,
        Func<string, JsonObject, TextWriter, bool> saveConfig)
    {
        if (!CopilotCredentials.LooksLikeToken(value)) { error.WriteLine($"That is not a token ({value.Length} characters, or a space or control character in it); nothing changed."); return 1; }
        // The same identity check a launch makes, against the login a launch would want (expectedLogin, else launch.copilotAccount),
        // so a token for the wrong account is never saved.
        var pinned = string.IsNullOrWhiteSpace(expectedLogin) ? Text(ConfigCommands.Object(ConfigCommands.Read(path), "launch"), "copilotAccount") : null;
        var checkedAccount = await check(name, value, string.IsNullOrWhiteSpace(expectedLogin) ? pinned : expectedLogin);
        if (checkedAccount.Refusal is { } why) { error.WriteLine($"Not saved: {why}."); return 1; }

        using (TargetLock(name))
        using (HostConfigFile.Lock(Path.GetDirectoryName(path)!))
        {
            var root = ConfigCommands.Read(path);
            var launch = ConfigCommands.Object(root, "launch");
            if (string.IsNullOrWhiteSpace(expectedLogin) && Text(launch, "copilotAccount") != pinned)
            { error.WriteLine($"Not saved: launch.copilotAccount changed in {path} while the token was checked; nothing changed. Run accounts set again."); return 1; }
            if (launch["tokens"] is not (null or JsonArray)) { error.WriteLine($"Not written: launch.tokens in {path} is not a list; nothing changed."); return 1; }
            var tokens = launch["tokens"] as JsonArray ?? new JsonArray();
            launch["tokens"] = tokens;
            for (var i = tokens.Count - 1; i >= 0; i--)
            {
                // As written, untrimmed: a padded name is invalid config for the whole-config check to refuse, not this token.
                var existing = tokens[i] is JsonObject o && o["name"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
                if (string.Equals(existing, name, StringComparison.Ordinal)) { tokens.RemoveAt(i); }
                else if (string.Equals(existing, name, StringComparison.OrdinalIgnoreCase))
                { error.WriteLine($"'{existing}' is already a token, and Credential Manager does not tell names apart by case; choose another name. Nothing changed."); return 1; }
            }
            var entry = new JsonObject { ["name"] = name, ["agent"] = agent };
            if (!string.IsNullOrWhiteSpace(expectedLogin)) { entry["expectedLogin"] = expectedLogin; }
            if (!string.IsNullOrWhiteSpace(note)) { entry["note"] = note; }
            tokens.Add(entry);
            // The whole new config is checked first, so a change that would be refused never replaces a saved value.
            if (ConfigCommands.Check(path, root, error) is null) { return 1; }

            var target = AgentTokenTarget(name);
            string? previous;
            try
            {
                previous = vault.Read(target);
                // Read is null for a saved value it cannot decode too, which a putback could not restore: left as it is.
                if (previous is null && vault.Exists(target))
                {
                    error.WriteLine($"Token '{name}' is saved in Credential Manager but cannot be read, so it is not replaced; remove {target} there first. Nothing changed.");
                    return 1;
                }
                vault.Write(target, value);
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or ExternalException or ArgumentException)
            {
                error.WriteLine($"Could not save token '{name}' in Credential Manager ({e.Message}); nothing changed.");
                return 1;
            }
            var saved = false;
            var putBack = true;
            try { saved = saveConfig(path, root, error); }
            finally { if (!saved) { putBack = PutBack(vault, target, previous, error); } }
            if (!saved) { error.WriteLine($"Token '{name}' was not saved: config.json could not be written{(putBack ? "; nothing changed" : "")}."); return 1; }
        }
        var also = profile == "default" ? "" : $" --profile {profile}";
        output.WriteLine($"Saved token '{name}' for {agent}{(expectedLogin is { Length: > 0 } ? $", as {expectedLogin}" : "")}, in this user's Credential Manager on this machine." +
            $" To launch {agent} with it: agent-bridge-host config set{also} launch.agents.{agent}.account '{{\"source\":\"token\",\"name\":\"{name}\"}}'. Restart agent-bridge-host serve{also} to apply it.");
        return 0;
    }

    // A failed putback is reported here, not thrown, so a config.json exception still reaches the caller as the cause.
    static bool PutBack(ICredentialVault vault, string target, string? previous, TextWriter error)
    {
        try { if (previous is null) { vault.Delete(target); } else { vault.Write(target, previous); } return true; }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or ExternalException or ArgumentException)
        {
            error.WriteLine($"{target} could not be put back in Credential Manager ({e.Message}): it holds the new value, " +
                (previous is null ? "which config.json does not list; remove it there." : "not the earlier one; run accounts set again."));
            return false;
        }
    }

    // The arguments without --profile and its name, which Program reads itself; null for a --profile with no name after it.
    internal static List<string>? WithoutProfile(IReadOnlyList<string> args)
    {
        var rest = new List<string>(args);
        var p = rest.IndexOf("--profile");
        if (p >= 0 && p + 1 >= rest.Count) { return null; }
        if (p >= 0) { rest.RemoveRange(p, 2); }
        return rest;
    }

    // A token's credential is this user's, the same for every profile, so its whole change (read, write, config.json, putback) is
    // serialized across profiles and processes, not only under the profile's config lock. Names are case-blind, as Credential Manager's.
    internal static IDisposable TargetLock(string name)
    {
        var mutex = new Mutex(false, TargetLockName(name));
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(30))) { throw new IOException($"token '{name}' is being changed by another accounts command; try again"); }
        }
        catch (AbandonedMutexException) { }
        catch { mutex.Dispose(); throw; }
        return new Held(mutex);
    }

    // Global\ and this user's SID: Credential Manager's value is shared by every logon session of the user (RDP, runas, a
    // service), which Local\ would not serialize (#7202 Q38/Q34 P2); the SID keeps other users' names apart. If another
    // account holds the name, opening it is denied and the command fails closed.
    internal static string TargetLockName(string name) =>
        $@"Global\AgentBridge.agent-token.{(OperatingSystem.IsWindows() ? System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value : null) ?? Environment.UserName}.{name.ToUpperInvariant()}";

    sealed class Held(Mutex mutex) : IDisposable
    {
        public void Dispose() { mutex.ReleaseMutex(); mutex.Dispose(); }
    }

    // How a refusal names what was typed: as written only if it is a name (AgentToken.IsName, which turns away anything secret-shaped).
    static string Shown(string typed) => AgentToken.IsName(typed) ? $"'{typed}'" : "That name (it looks like a token, so it is not repeated)";

    static bool Reserved(string name) => name.Equals("login", StringComparison.OrdinalIgnoreCase) || name.Equals("default", StringComparison.OrdinalIgnoreCase);

    // A string member as LaunchConfig reads it (trimmed), or null for anything else (a hand-edited config may hold a number).
    static string? Text(JsonNode? node, string member) =>
        node is JsonObject o && o[member] is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : null;

    static string AgentTokenTarget(string name) => new AgentToken(name, "copilot", null).Target;
}
