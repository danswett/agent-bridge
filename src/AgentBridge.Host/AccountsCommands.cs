using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;

namespace AgentBridge.Host;

// Named launch tokens and each agent's account source, at the machine (docs/design/agent-accounts.md, docs/host-config.md):
//
//   agent-bridge-host accounts list
//   agent-bridge-host accounts set <name> --agent copilot|agency [--expected-login <login>] [--note <text>]
//   agent-bridge-host accounts remove <name>
//   agent-bridge-host accounts use <agent> login|default|<name>
//   agent-bridge-host accounts import-env <name> [--use]
//
// A value is typed masked or piped in, never taken as an argument (the shell's history, the process list), and never
// printed: config.json holds names only, the value is this user's Windows generic credential AgentBridge/agent-token/<name>.
// Phase 1: only Copilot and Agency (which runs the Copilot CLI) take a token; Claude and Codex are login-only (Eng ruling Q3).
public static class AccountsCommands
{
    public const string LegacyVariable = "COPILOT_GITHUB_TOKEN";
    static readonly string[] TokenAgents = ["copilot", "agency"];

    // Whether these arguments change anything, rather than only list: for a person only (Program's Refused).
    public static bool Writes(IReadOnlyList<string> args) => args.ElementAtOrDefault(1) is "set" or "remove" or "use" or "import-env";

    // vault: null off Windows. readSecret: the masked prompt or a piped line. userToken: the user-level COPILOT_GITHUB_TOKEN.
    // check: GitHub's answer for a token (name, value, expectedLogin), the launch's own identity check, before it is saved.
    // saveConfig: writes config.json (ConfigCommands.Save); tests hand in one that fails, the same on every platform (Copilot review, #7202).
    public static async Task<int> RunAsync(IReadOnlyList<string> args, string folder, ICredentialVault? vault, Func<string?> readSecret,
        Func<string?> userToken, Func<string, string, string?, Task<LaunchAccount>> check, TextWriter output, TextWriter error, string? profileRoot = null, string profile = "default",
        Func<string, JsonObject, TextWriter, bool>? saveConfig = null)
    {
        var path = Path.Combine(folder, HostSettings.FileName);
        saveConfig ??= (path, root, error) => ConfigCommands.Save(path, root, error);
        try
        {
            switch (args.ElementAtOrDefault(1))
            {
                case "list" when args.Count == 2:
                    return List(folder, vault, userToken, output);
                case "set" when args.Count >= 3 && Options(args) is { } options:
                    {
                        if (options.GetValueOrDefault("--agent") is not { } agent) { return Usage(error); }
                        if (Ready(args[2], agent, vault, error) is { } refused) { return refused; }
                        error.Write($"Token for '{args[2]}' (masked; or pipe it in): ");
                        var value = readSecret()?.Trim();
                        if (string.IsNullOrEmpty(value)) { error.WriteLine("Nothing was entered; nothing changed."); return 1; }
                        return await Save(path, vault!, args[2], agent, options.GetValueOrDefault("--expected-login"), options.GetValueOrDefault("--note"), value, use: false, check, output, error, saveConfig, profile: profile);
                    }
                case "import-env" when args.Count >= 3:
                    {
                        if (Ready(args[2], "copilot", vault, error) is { } refused) { return refused; }
                        var value = userToken()?.Trim();
                        if (string.IsNullOrEmpty(value)) { error.WriteLine($"{LegacyVariable} is not set in your user environment; nothing to import."); return 1; }
                        // A config serve would not read as written gives launch defaults, so no copilotAccount pin to check the token against.
                        var (settings, problem) = HostSettings.Load(folder);
                        if (problem is not null || settings.LaunchProblems.Count > 0)
                        {
                            foreach (var p in settings.LaunchProblems.Prepend(problem).OfType<string>()) { error.WriteLine(p); }
                            error.WriteLine("Fix config.json first; nothing was imported.");
                            return 1;
                        }
                        var code = await Save(path, vault!, args[2], "copilot", settings.Launch.CopilotAccount, "imported from " + LegacyVariable, value, args.Contains("--use"), check, output, error, saveConfig, pinned: true, profile: profile);
                        if (code == 0) { output.WriteLine($"{LegacyVariable} in your user environment is unchanged; remove it yourself once launches use the saved token."); }
                        return code;
                    }
                case "remove" when args.Count == 3:
                    return Remove(path, vault, args[2], profileRoot, output, error);
                case "use" when args.Count == 4:
                    return Use(path, vault, args[2], args[3], output, error);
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
        error.WriteLine("usage: agent-bridge-host accounts list | accounts set <name> --agent copilot|agency [--expected-login <login>] [--note <text>]");
        error.WriteLine("       agent-bridge-host accounts remove <name> | accounts use <agent> login|default|<name> | accounts import-env <name> [--use]   [--profile <name>]");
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
        if (Reserved(name)) { error.WriteLine($"'{name}' is a word `accounts use` takes as itself; choose another token name."); return 2; }
        if (!TokenAgents.Contains(agent))
        {
            error.WriteLine(Launchers.Find(agent) is null ? $"{Shown(agent)} is not an agent: agency, copilot, claude or codex." : $"Only copilot and agency take a token in this release; {agent} uses its own sign-in.");
            return 2;
        }
        if (vault is null) { error.WriteLine("Named tokens need Windows' Credential Manager, which this machine does not have; nothing changed."); return 1; }
        return null;
    }

    static int List(string folder, ICredentialVault? vault, Func<string?> userToken, TextWriter output)
    {
        var (settings, problem) = HostSettings.Load(folder);
        if (problem is not null) { output.WriteLine(problem); }
        foreach (var p in settings.LaunchProblems) { output.WriteLine(p); }
        var launch = settings.Launch;
        if (launch.Tokens.Count == 0) { output.WriteLine("No named token. Add one with: agent-bridge-host accounts set <name> --agent copilot|agency"); }
        foreach (var t in launch.Tokens)
        {
            var saved = vault is null ? "no credential store" : Exists(vault, t.Target) ? "saved" : "not saved";
            output.WriteLine($"{t.Name}\t{t.Agent}\t{(t.ExpectedLogin is { } l ? "as " + l : "any login")}\t{saved}{(t.Note is { } n ? "\t" + n : "")}");
        }
        foreach (var agent in new[] { "copilot", "agency", "claude", "codex" })
        {
            var source = launch.Agent(agent).Account switch
            {
                { Login: true } => "its own stored login",
                { Token: { } name } => $"token '{name}'",
                // Agency runs the Copilot CLI, so its default is Copilot's (LaunchService.CheckAgentAccount).
                _ => agent is "copilot" or "agency" ? $"{LegacyVariable} from your user environment (default)" : "its own sign-in (default)",
            };
            output.WriteLine($"{agent}: {source}");
        }
        // The migration offer (Eng condition b): offered only; the variable keeps being read until a person saves it.
        if (launch.Agent("copilot").Account is null && !string.IsNullOrWhiteSpace(userToken()))
        {
            output.WriteLine($"{LegacyVariable} is set in your user environment and Copilot launches read it. To keep it as a named token instead: " +
                "agent-bridge-host accounts import-env <name> --use");
        }
        return 0;
    }

    static bool Exists(ICredentialVault vault, string target)
    {
        try { return vault.Exists(target); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or ExternalException) { return false; }
    }

    static async Task<int> Save(string path, ICredentialVault vault, string name, string agent, string? expectedLogin, string? note, string value, bool use,
        Func<string, string, string?, Task<LaunchAccount>> check, TextWriter output, TextWriter error, Func<string, JsonObject, TextWriter, bool> saveConfig,
        bool pinned = false, string profile = "default")
    {
        if (!CopilotCredentials.LooksLikeToken(value)) { error.WriteLine($"That is not a token ({value.Length} characters, or a space or control character in it); nothing changed."); return 1; }
        // The same identity check a launch makes, against the login a launch would want (expectedLogin, else launch.copilotAccount),
        // so a token for the wrong account is never saved.
        var copilotPin = string.IsNullOrWhiteSpace(expectedLogin) ? Text(ConfigCommands.Object(ConfigCommands.Read(path), "launch"), "copilotAccount") : null;
        var checkedAccount = await check(name, value, string.IsNullOrWhiteSpace(expectedLogin) ? copilotPin : expectedLogin);
        if (checkedAccount.Refusal is { } why) { error.WriteLine($"Not saved: {why}."); return 1; }

        using (TargetLock(name))
        using (HostConfigFile.Lock(Path.GetDirectoryName(path)!))
        {
            var root = ConfigCommands.Read(path);
            // A pinned login is launch.copilotAccount as it was before GitHub answered; another writer may have changed it since.
            if (pinned && (Check(root, path, error) is not { } now || now.CopilotAccount != expectedLogin))
            {
                error.WriteLine("launch.copilotAccount changed while the token was being checked; run this again. Nothing changed.");
                return 1;
            }
            var launch = ConfigCommands.Object(root, "launch");
            if (string.IsNullOrWhiteSpace(expectedLogin) && Text(launch, "copilotAccount") != copilotPin)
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
            if (use) { SetAccount(launch, agent, new JsonObject { ["source"] = "token", ["name"] = name }); }
            // The whole new config is checked first, so a change that would be refused never replaces a saved value.
            if (ConfigCommands.Check(path, root, error) is null) { return 1; }

            var target = AgentTokenTarget(name);
            string? previous;
            try
            {
                previous = vault.Read(target);
                // Read is null for a saved value it cannot decode or that does not read as a token, which a putback could not restore
                // if config.json then fails: left as it is.
                if (previous is null && vault.Exists(target))
                {
                    error.WriteLine($"Token '{name}' is saved in Credential Manager but cannot be read as a token, so it is not replaced; remove it first (cmdkey /delete:{target}). Nothing changed.");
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
            (use ? $" {agent} launches now use it." : $" To launch {agent} with it: agent-bridge-host accounts use {agent} {name}{also}") + $" Restart agent-bridge-host serve{also} to apply it.");
        return 0;
    }

    // Credential Manager ignores case, so `Work` is the same credential as `work`: names are matched as it would.
    static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    static int Remove(string path, ICredentialVault? vault, string name, string? profileRoot, TextWriter output, TextWriter error)
    {
        if (!AgentToken.IsName(name)) { error.WriteLine($"{Shown(name)} is not a token name."); return 2; }
        // AgentBridge/agent-token/<name> is this Windows user's, shared by every profile: each profile's config is locked, in one order
        // so two removes never wait on each other, and the value is deleted only when no other profile lists or uses the name.
        var self = Path.GetFullPath(Path.GetDirectoryName(path)!);
        var locked = profileRoot is null || !Directory.Exists(profileRoot) ? [] : Directory.EnumerateDirectories(profileRoot)
            .Where(d => AgentBridge.Transport.ProfileFolders.IsValidProfile(Path.GetFileName(d)) && File.Exists(Path.Combine(d, HostSettings.FileName))
                && !string.Equals(Path.GetFullPath(d), self, StringComparison.OrdinalIgnoreCase)).ToList();
        var held = new List<FileStream>();
        try
        {
            foreach (var f in locked.Append(self).Order(StringComparer.OrdinalIgnoreCase)) { held.Add(HostConfigFile.Lock(f)); }
            var root = ConfigCommands.Read(path);
            var launch = root["launch"] as JsonObject;
            var users = (launch?["agents"] as JsonObject)?.Where(a => Same(Text((a.Value as JsonObject)?["account"], "name"), name)).Select(a => a.Key).ToList() ?? [];
            if (users.Count > 0)
            {
                error.WriteLine($"Token '{name}' is in use by {string.Join(", ", users)}; first run agent-bridge-host accounts use <agent> login|default. Nothing changed.");
                return 1;
            }
            var others = OtherProfiles(profileRoot, self, name, Same);
            var listed = 0;
            if (launch?["tokens"] is JsonArray tokens)
            {
                for (var i = tokens.Count - 1; i >= 0; i--)
                {
                    if (Same(Text(tokens[i], "name"), name)) { tokens.RemoveAt(i); listed++; }
                }
            }
            if (listed > 0 && !ConfigCommands.Save(path, root, error)) { return 1; }
            if (others.Count > 0)
            {
                if (listed == 0) { error.WriteLine($"Token '{name}' is not listed in this profile; still used by profile {string.Join(", ", others)}."); return 1; }
                output.WriteLine($"Removed token '{name}' from this profile; its saved value stays, still used by profile {string.Join(", ", others)}. Restart agent-bridge-host serve to apply it.");
                return 0;
            }
            bool deleted;
            try { deleted = vault?.Delete(AgentTokenTarget(name)) ?? false; }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or ExternalException)
            {
                error.WriteLine($"Could not remove token '{name}' from Credential Manager ({e.Message}).");
                return 1;
            }
            if (listed == 0 && !deleted) { error.WriteLine($"No token is named '{name}'."); return 1; }
        }
        finally { held.ForEach(h => h.Dispose()); }
        output.WriteLine($"Removed token '{name}'. Restart agent-bridge-host serve to apply it.");
        return 0;
    }

    // The profiles beside this one that list or launch with the token; one whose settings cannot be read is counted as using it.
    static List<string> OtherProfiles(string? root, string folder, string name, Func<string?, string, bool> same)
    {
        if (root is null || !Directory.Exists(root)) { return []; }
        var found = new List<string>();
        foreach (var other in Directory.EnumerateDirectories(root).Order(StringComparer.OrdinalIgnoreCase))
        {
            var profile = Path.GetFileName(other);
            var config = Path.Combine(other, HostSettings.FileName);
            if (!AgentBridge.Transport.ProfileFolders.IsValidProfile(profile) || string.Equals(Path.GetFullPath(other), folder, StringComparison.OrdinalIgnoreCase)) { continue; }
            bool? uses;
            // Only a config.json the folder plainly lacks is no use. Any failure, not only a JsonException (a duplicate name is an
            // ArgumentException, thrown when its object is first read), or a shape serve does not read, leaves its use unknown.
            // A link (symlink or other reparse point) is not the plain file serve reads, so its use is unknown too, as is a file
            // serve refuses whole (a newer schema, say), whatever its launch section holds.
            try { uses = !Directory.EnumerateFileSystemEntries(other, HostSettings.FileName).Any() ? false
                    : !File.Exists(config) || File.GetAttributes(config).HasFlag(FileAttributes.ReparsePoint) ? null
                    : HostSettings.Parse(File.ReadAllText(config), config).Problem is not null ? null
                    : Uses(ConfigCommands.Read(config)["launch"], name, same); }
            catch (Exception e) when (e is not OperationCanceledException) { uses = null; }
            if (uses is null) { found.Add($"'{profile}' (its config.json could not be read)"); }
            else if (uses == true) { found.Add($"'{profile}'"); }
        }
        return found;
    }

    // Whether these launch settings list or launch with the token; null when their shape is not the one serve reads.
    static bool? Uses(JsonNode? node, string name, Func<string?, string, bool> same)
    {
        static bool Name(JsonNode? node, out string? text)
        {
            text = node is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : null;
            return text is not null;
        }
        if (node is null) { return false; }
        // A section serve does not read (it turns launching off) is unknown, whichever names it carries (Q2: fail closed).
        using (var section = System.Text.Json.JsonDocument.Parse(node.ToJsonString())) { if (LaunchConfig.SectionUnread(LaunchConfig.Read(section.RootElement).Problems)) { return null; } }
        if (node is not JsonObject launch || launch["tokens"] is not (null or JsonArray) || launch["agents"] is not (null or JsonObject)) { return null; }
        var uses = false;
        foreach (var token in launch["tokens"] as JsonArray ?? [])
        {
            if (token is not JsonObject t || !Name(t["name"], out var listed)) { return null; }
            uses |= same(listed, name);
        }
        foreach (var (_, agent) in launch["agents"] as JsonObject ?? [])
        {
            if (agent is not (null or JsonObject) || agent?["account"] is not (null or JsonObject)) { return null; }
            if (agent?["account"]?["name"] is { } account) { if (!Name(account, out var named)) { return null; } uses |= same(named, name); }
        }
        return uses;
    }

    static int Use(string path, ICredentialVault? vault, string agent, string choice, TextWriter output, TextWriter error)
    {
        if (Launchers.Find(agent) is null) { error.WriteLine($"{Shown(agent)} is not an agent: agency, copilot, claude or codex."); return 2; }
        JsonObject? account = choice switch
        {
            "default" => null,
            "login" => new JsonObject { ["source"] = "login" },
            _ => new JsonObject { ["source"] = "token", ["name"] = choice },
        };
        string? warning = null;
        if (account?["name"] is not null && Ready(choice, agent, vault, error) is { } refused) { return refused; }
        using (HostConfigFile.Lock(Path.GetDirectoryName(path)!))
        {
            var root = ConfigCommands.Read(path);
            if (account?["name"] is not null)
            {
                // Checked against the file as it is under the lock, so a remove running alongside cannot leave this naming nothing.
                if (Check(root, path, error) is not { } launch) { return 1; }
                var listed = launch.Tokens.FirstOrDefault(t => t.Name == choice);
                if (listed is null || !TokenAgents.Contains(listed.Agent))
                {
                    error.WriteLine($"No token for copilot or agency is named '{choice}'; add it with agent-bridge-host accounts set {choice} --agent {agent}. Nothing changed.");
                    return 1;
                }
                if (!Exists(vault!, listed.Target)) { warning = $" Token '{choice}' is listed but not saved here, so launches will be refused until it is: agent-bridge-host accounts set {choice} --agent {listed.Agent}"; }
            }
            SetAccount(ConfigCommands.Object(root, "launch"), agent, account);
            if (!ConfigCommands.Save(path, root, error)) { return 1; }
        }
        var what = choice switch { "default" => "its default", "login" => "its own stored login", _ => $"token '{choice}'" };
        output.WriteLine($"{agent} launches use {what}." + (warning ?? "") + " Restart agent-bridge-host serve to apply it.");
        return 0;
    }

    static void SetAccount(JsonObject launch, string agent, JsonObject? account)
    {
        var agents = ConfigCommands.Object(launch, "agents");
        if (account is null) { (agents[agent] as JsonObject)?.Remove("account"); return; }
        ConfigCommands.Object(agents, agent)["account"] = account;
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
        var mutex = new Mutex(false, @"Local\AgentBridge.agent-token." + name.ToUpperInvariant());
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(30))) { throw new IOException($"token '{name}' is being changed by another accounts command; try again"); }
        }
        catch (AbandonedMutexException) { }
        catch { mutex.Dispose(); throw; }
        return new Held(mutex);
    }

    sealed class Held(Mutex mutex) : IDisposable
    {
        public void Dispose() { mutex.ReleaseMutex(); mutex.Dispose(); }
    }

    // How a refusal names what was typed: as written only if AgentToken.IsLogin accepts it (#9624's one secret-shape rule).
    static string Shown(string typed) => AgentToken.IsLogin(typed) ? $"'{typed}'" : "That name (it looks like a token, so it is not repeated)";

    static bool Reserved(string name) => name.Equals("login", StringComparison.OrdinalIgnoreCase) || name.Equals("default", StringComparison.OrdinalIgnoreCase);

    // The launch settings this root would give serve (names as it reads them, trimmed), or null having said why.
    static LaunchConfig? Check(JsonObject root, string path, TextWriter error)
    {
        if (ConfigCommands.Check(path, root, error) is not { } text) { return null; }
        return HostSettings.Parse(text, path).Settings.Launch;
    }

    // A string member as LaunchConfig reads it (trimmed), or null for anything else (a hand-edited config may hold a number).
    static string? Text(JsonNode? node, string member) =>
        node is JsonObject o && o[member] is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : null;

    static string AgentTokenTarget(string name) => new AgentToken(name, "copilot", null).Target;
}
