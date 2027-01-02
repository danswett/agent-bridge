using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Hooks;
using AgentBridge.Host.Core.Intake;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Migration;
using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Explicit opt-in for machines with no legacy installation. Migration keeps its own
// registrations and shared runtime; this path never writes anything under the legacy home.
public sealed partial class StandaloneHooks(
    string profile, IntakeState.AgentHomes homes, string hookSource, string legacyHome,
    Func<string?> active, IAgentLocator locator, ICommandRunner codex, Func<string, string?>? processUsing = null)
{
    const string OwnerFile = "agent-bridge-owner.json";
    const string Marketplace = "agent-bridge";
    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };
    string HookFolder => Path.Combine(profile, "hooks");
    // Set by Preflight, which every install and removal runs first.
    MigrationRecord.HookRecord? adopted;
    internal bool UsesMigratedHook => adopted is not null;
    internal AgentMcpRegistrationNotice? McpRegistration { get; private set; }
    string Hook => adopted?.Path ?? Path.Combine(HookFolder, "agent-bridge-host-hook.exe");
    string Runtime => Path.Combine(profile, "runtime");
    string CodexMarketplace => Path.Combine(HookFolder, "codex");
    string Instructions(string agent) => agent switch
    {
        "copilot" => Path.Combine(homes.Copilot, "instructions", "agent-bridge.instructions.md"),
        "claude" => Path.Combine(homes.Claude, "CLAUDE.md"),
        "codex" => Path.Combine(homes.Codex, "AGENTS.md"),
        _ => throw new ArgumentException("Choose copilot (also Agency), claude or codex."),
    };
    string InstructionBackup(string agent) => Path.Combine(HookFolder, "backups", "instructions", $"{agent}.bin");

    internal bool OwnsAgent(string agent)
    {
        var path = Path.Combine(Home(agent), OwnerFile);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException)
        {
            _ = PhysicalHome(Home(agent));
            return false;
        }
        if ((attributes & FileAttributes.Directory) != 0)
        {
            throw new InvalidDataException($"{path} is a directory, not an ownership record; it was left alone");
        }
        var record = Read(path);
        if (!HasCurrentOwnerVersion(record) || (string?)record["profile"] is not { } owner || !Path.IsPathFullyQualified(owner))
        {
            throw new InvalidDataException($"{path} has unrecognized ownership; inspect it before cleanup");
        }
        return Same(owner, profile);
    }

    string Home(string agent) => agent switch
    {
        "copilot" => homes.Copilot,
        "claude" => homes.Claude,
        "codex" => homes.Codex,
        _ => throw new ArgumentException("Choose copilot (also Agency), claude or codex."),
    };

    static JsonObject Read(string path) => Parse(path, File.ReadAllBytes(path));

    static JsonObject Parse(string path, byte[] bytes) => JsonNode.Parse(Registrations.Decode(bytes),
        documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) as JsonObject
        ?? throw new InvalidDataException($"{path} is not a JSON object; it was left alone");

    static bool HasCurrentOwnerVersion(JsonObject record) =>
        record["version"] is JsonValue value && value.TryGetValue<int>(out var version) && version == 1;

    static byte[] Bytes(JsonNode value) => Encoding.UTF8.GetBytes(value.ToJsonString(Pretty) + Environment.NewLine);

    static void Write(string path, JsonNode value) => DurableFile.Replace(path, Bytes(value), MigrationRecord.Hash(path));

    internal void CheckInstall(string agent) => Preflight(agent, removing: false, commit: false);

    void Preflight(string agent, bool removing, bool commit = true)
    {
        _ = Home(agent);
        var copilotHome = PhysicalHome(homes.Copilot);
        var claudeHome = PhysicalHome(homes.Claude);
        var codexHome = PhysicalHome(homes.Codex);
        if (Same(copilotHome, claudeHome) || Same(copilotHome, codexHome) || Same(claudeHome, codexHome))
        {
            throw new InvalidOperationException("Copilot, Claude and Codex require separate agent homes; shared hook ownership cannot be safely installed or removed. Inspect existing registrations before changing these homes.");
        }
        var instructionTargets = new[] { "copilot", "claude", "codex" }.Select(agent =>
        {
            var target = DurableFile.Target(Instructions(agent));
            return Path.Combine(PhysicalHome(Path.GetDirectoryName(target)!), Path.GetFileName(target));
        }).ToArray();
        if (Same(instructionTargets[0], instructionTargets[1]) || Same(instructionTargets[0], instructionTargets[2])
            || Same(instructionTargets[1], instructionTargets[2]))
        {
            throw new InvalidOperationException("Agents require separate instruction files; shared targets cannot be safely installed or removed.");
        }
        if (active() is { } why) { throw new InvalidOperationException($"agent-ha-bridge is active or cannot be checked ({why}); use Migrate instead"); }
        var (state, problem) = IntakeState.Load(profile);
        // A profile migrate completed may add Codex (#3648): its retained legacy root is the
        // rollback copy, not fresh state. Any other profile with a legacy root, even a stopped
        // one, must go through its reversible migration, not acquire a second set of hooks.
        var found = agent == "codex" && problem is null ? Migrated(state) : null;
        // A read-only check from another flow must not change what a running install or removal uses.
        if (commit) { adopted = found; }
        // A full install goes to Migrate and anything unclear refuses; an unused leftover passes here
        // and is renamed aside by InstallAsync, once every other check has passed (#3644).
        if (found is null && Directory.Exists(legacyHome) && JudgeLegacy() is var legacy && (removing || legacy.Kind != LegacyKind.Dead)) { throw new InvalidOperationException(legacy.Refusal); }
        if (problem is not null) { throw new InvalidOperationException(problem); }
        if (found is null && (state is { Standalone: false } || File.Exists(Path.Combine(profile, MigrationRecord.FileName))))
        {
            throw new InvalidOperationException("this profile belongs to a migration; use migration status or rollback");
        }
        // A migrated profile keeps the runtime and bridge home migrate wrote; only the homes must agree.
        if (state is not null && (state.Homes is not { } saved || !Same(saved.Copilot, homes.Copilot)
            || !Same(saved.Claude, homes.Claude) || !Same(saved.Codex, homes.Codex)
            || (found is null && (!Same(state.RuntimeRoot, Runtime) || !Same(state.BridgeHome, profile)))))
        {
            throw new InvalidOperationException("this profile already uses different agent homes or a different runtime");
        }
        var owner = Path.Combine(Home(agent), OwnerFile);
        if (File.Exists(owner))
        {
            var record = Read(owner);
            if (!HasCurrentOwnerVersion(record) || (string?)record["profile"] is not { } owned || !Same(owned, profile))
            {
                throw new InvalidOperationException($"{owner} belongs to another installation; it was left alone");
            }
        }
        else if (removing) { throw new InvalidOperationException($"{agent} has no hook registration owned by this profile"); }
        if (!removing && !File.Exists(hookSource)) { throw new FileNotFoundException("The native hook is missing beside the host; reinstall the app.", hookSource); }
        // Migrate re-pointed the other agents' registrations; they are not this Codex add's concern.
        foreach (var path in new[] { Path.Combine(homes.Copilot, "hooks", "decision-notifier.json"), Path.Combine(homes.Claude, "ha-bridge"),
            Path.Combine(homes.Codex, "agent-ha-bridge-owner.json"),
            Path.Combine(homes.Copilot, "instructions", "agent-ha-bridge.instructions.md") }.Where(p => found is null || Same(Path.GetDirectoryName(p)!, homes.Codex)))
        {
            if (File.Exists(path) || Directory.Exists(path)) { throw new InvalidOperationException($"{path} is a legacy registration; use Migrate"); }
        }
        foreach (var path in found is null ? new[] { Instructions("claude"), Instructions("codex"), Path.Combine(homes.Codex, "AGENTS.override.md") }
            : new[] { Instructions("codex"), Path.Combine(homes.Codex, "AGENTS.override.md") })
        {
            ManagedInstructions.CheckLegacy(path);
        }
        var claudeSettings = Path.Combine(homes.Claude, "settings.json");
        if (found is null && File.Exists(claudeSettings))
        {
            var claudeOwner = Path.Combine(homes.Claude, OwnerFile);
            var record = File.Exists(claudeOwner) ? Read(claudeOwner) : null;
            var owned = record is not null && HasCurrentOwnerVersion(record)
                && (string?)record["profile"] is { } ownedProfile && Same(ownedProfile, profile);
            if (HasBridgeCommands(Read(claudeSettings), owned))
            {
                throw new InvalidOperationException($"{claudeSettings} retains legacy or unowned bridge commands; use Migrate or inspect the registrations; it was left alone");
            }
        }
    }

    // The migrated profile's hook, when migrate finished and nothing else is half-done; null for
    // every other profile (fresh, mid-migration, rolled back or unreadable), which keep refusing.
    MigrationRecord.HookRecord? Migrated(IntakeState? state) =>
        state is { Standalone: false, Homes: not null } && MigrationRecord.Load(profile) is ({ State: "migrated", Hook: { } hook }, null)
            && Path.IsPathFullyQualified(hook.Path) ? hook : null;

    // Migrate's hook keeps its own pointer at the runtime migrate chose, so a migrated profile only
    // brings the hook up to this version, by the same recoverable swap migrate uses, and never
    // writes a pointer of its own (that would be a second runtime).
    void RefreshHook()
    {
        if (adopted is null) { RefreshFiles(profile, hookSource); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(adopted.Path)!);
        Migrator.RecoverHook(adopted.Path);
        if (MigrationRecord.Hash(adopted.Path) != MigrationRecord.Hash(hookSource)) { Migrator.CopyHook(hookSource, adopted.Path); }
    }

    internal static bool Same(string left, string right) =>
        string.Equals(Normal(left), Normal(right), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static string Normal(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) { path = @"\\" + path[8..]; }
            else if (path.StartsWith(@"\\?\", StringComparison.Ordinal) && Path.IsPathFullyQualified(path[4..])) { path = path[4..]; }
        }
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    static string PhysicalHome(string path)
    {
        var current = Normal(path);
        var missing = new Stack<string>();
        // A fresh home may not exist yet, but its parent can already be a junction.
        while (!Directory.Exists(current))
        {
            if (File.Exists(current) || new DirectoryInfo(current).LinkTarget is not null)
            {
                throw new InvalidOperationException($"{path} has a file or unresolved link in its agent home path; inspect it before hook setup or removal");
            }
            missing.Push(Path.GetFileName(current));
            current = Path.GetDirectoryName(current)
                ?? throw new InvalidOperationException($"{path} has no readable parent directory; hook setup or removal cannot verify ownership");
        }
        var physical = Folders.Physical(current)
            ?? throw new InvalidOperationException($"{path} cannot be physically resolved; hook setup or removal cannot verify ownership");
        while (missing.TryPop(out var part)) { physical = Path.Combine(physical, part); }
        return physical;
    }

    LaunchConfig LaunchSettings()
    {
        var (settings, problem) = HostSettings.Load(profile);
        if (problem is not null || settings.LaunchProblems.Count > 0)
        {
            throw new InvalidOperationException($"Hook setup cannot use this profile's launch settings: {problem ?? string.Join("; ", settings.LaunchProblems)}");
        }
        return settings.Launch;
    }

    public async Task InstallAsync(string agent, bool dryRun, TextWriter output, CancellationToken ct = default, bool registerMcp = false)
    {
        McpRegistration = null;
        Preflight(agent, removing: false);
        using var held = dryRun ? null : Lock(profile);
        Preflight(agent, removing: false);
        var launcher = Launchers.Find(agent)!;
        var launch = LaunchSettings();
        var executable = locator.Find(launcher, launch.Agent(agent));
        if (agent == "copilot") { executable ??= locator.Find(Launchers.Find("agency")!, launch.Agent("agency")); }
        if (executable is null) { throw new InvalidOperationException($"{agent} is not installed; no hooks were registered"); }
        await CheckUnselectedCodexAsync(agent, ct);
        var owner = Path.Combine(Home(agent), OwnerFile);
        var ownerBefore = MigrationRecord.Hash(owner);
        var owned = ownerBefore is not null;
        var marketplacePresent = false;
        var path = agent == "copilot" ? Path.Combine(homes.Copilot, "hooks", "agent-bridge.json") : Path.Combine(homes.Claude, "settings.json");
        JsonObject? root = null;
        string? before = null;
        if (agent != "codex")
        {
            before = MigrationRecord.Hash(path);
            root = before is null ? new JsonObject() : Read(path);
            if (agent == "copilot" && before is not null && !owned) { throw new InvalidOperationException($"{path} has no ownership record; it was left alone"); }
            if (agent == "claude" && !owned && HasBridgeCommands(root))
            {
                throw new InvalidOperationException($"{path} already mentions bridge hooks without this profile's ownership record; it was left alone");
            }
            Register(root, agent);
        }
        else
        {
            if (Hook.Any(char.IsWhiteSpace)) { throw new InvalidOperationException("Codex cannot run a hook from a path with spaces; choose a profile root without spaces"); }
            // Codex refuses a CODEX_HOME that does not exist yet. There can be no configured
            // marketplace there; writing ownership below creates it before the first CLI write.
            marketplacePresent = Directory.Exists(homes.Codex) && await CheckMarketplaceAsync(executable, owned, ct);
        }
        if (agent == "codex") { ManagedInstructions.CheckNotShadowed(Path.Combine(homes.Codex, "AGENTS.override.md")); }
        var instructions = ManagedInstructions.Plan(Instructions(agent), profile, removing: false);
        var mcp = agent == "copilot" && registerMcp ? McpPlan(true) : null;
        var otherMcp = agent != "copilot" && registerMcp ? await PlanMcpAsync(agent, output, ct) : null;
        Preflight(agent, removing: false);
        output.WriteLine($"{(dryRun ? "Would register" : "Registering")} {agent} hooks for {profile}; runtime {Runtime}.");
        // Preflight let a leftover through only as unused; it is judged again here, just before it is renamed.
        var retiring = adopted is null && Directory.Exists(legacyHome);
        if (dryRun)
        {
            mcp?.Describe(output, dryRun: true);
            if (retiring) { output.WriteLine($"Would rename {legacyHome}, an unused older bridge folder, to {LegacyHome.Target(legacyHome, DateTimeOffset.UtcNow)}."); }
            return;
        }
        if (retiring)
        {
            var verdict = JudgeLegacy();
            if (verdict.Kind != LegacyKind.Dead) { throw new InvalidOperationException(verdict.Refusal); }
            var moved = LegacyHome.Retire(legacyHome, profile, DateTimeOffset.UtcNow);
            output.WriteLine($"Retired the unused older bridge folder: renamed '{legacyHome}' to '{moved}'. Undo: Rename-Item -LiteralPath '{moved}' -NewName '{Path.GetFileName(legacyHome)}'");
        }
        if (agent == "claude" && before is not null)
        {
            var backup = Path.Combine(HookFolder, "backups", "claude-settings.json");
            if (!File.Exists(backup)) { DurableFile.Replace(backup, File.ReadAllBytes(path), null); }
        }
        // Save ownership first: an interrupted install can be safely retried or removed. The
        // record is rewritten without setupCompleted, so an earlier completed setup cannot
        // outlive a repair that fails below; readiness reports this record as incomplete.
        var incomplete = Bytes(new JsonObject { ["version"] = 1, ["profile"] = profile });
        DurableFile.Replace(owner, incomplete, ownerBefore);
        if (otherMcp != null) { await otherMcp(ct); }
        RefreshHook();
        mcp?.Apply(output);
        if (mcp != null) { McpRegistration = mcp.Notice; ClearMcpOptOut(); }
        instructions.Apply(InstructionBackup(agent));
        if (root is not null) { DurableFile.Replace(path, Bytes(root), before); }
        else
        {
            WriteCodexPlugin();
            if (!marketplacePresent) { await RunCodexAsync(executable, ["plugin", "marketplace", "add", CodexMarketplace], ct); }
            await RunCodexAsync(executable, ["plugin", "add", $"{Marketplace}@{Marketplace}"], ct);
        }
        // A migrated profile's intake.json is migrate's and stays byte for byte as it wrote it.
        if (adopted is null)
        {
            var (state, _) = IntakeState.Load(profile);
            var savedState = state ?? new IntakeState(Runtime, profile, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow)
            {
                Standalone = true, Homes = homes,
            };
            if (savedState.Homes is { ClaudeConfigDirExplicit: null } saved && homes.ClaudeConfigDirExplicit is { } explicitConfigDir)
            {
                savedState = savedState with { Homes = saved with { ClaudeConfigDirExplicit = explicitConfigDir } };
            }
            savedState.Save(profile);
        }
        // Only now, after registrations, the Codex plugin and intake are all written, does the
        // record say setup completed. That is setup evidence, not proof that hooks run.
        DurableFile.Replace(owner, Bytes(new JsonObject { ["version"] = 1, ["profile"] = profile, ["setupCompleted"] = true }),
            MigrationRecord.Hash(incomplete));
        output.WriteLine(adopted is null ? $"Registered. Restart the host from the {Product.App}, then start new agent sessions to load the hooks."
            : "Registered on the migrated runtime; the host keeps running. Start new Codex sessions to load the hook.");
        if (agent == "codex") { output.WriteLine("Start Codex at this machine and approve its hook trust prompt once; until then Codex silently skips its hooks."); }
    }

    LegacyVerdict JudgeLegacy() => LegacyHome.Assess(legacyHome, homes, DateTimeOffset.UtcNow, processUsing ?? LegacyHome.ProcessUsing);

    // Undoes a Set up's rename of the legacy folder, if nothing has taken its name since.
    public void RestoreLegacy(TextWriter output)
    {
        using var held = Lock(profile);
        output.WriteLine($"Restored {LegacyHome.Restore(legacyHome, profile)}. Set up refuses again while it is there; use Migrate, or retire it again with Set up.");
    }

    public async Task RemoveAsync(string agent, bool dryRun, TextWriter output, CancellationToken ct = default)
    {
        McpRegistration = null;
        Preflight(agent, removing: true);
        using var held = dryRun ? null : Lock(profile);
        Preflight(agent, removing: true);
        await CheckUnselectedCodexAsync(agent, ct);
        string? executable = null;
        var present = false;
        JsonObject? root = null;
        string? before = null;
        var path = agent == "copilot" ? Path.Combine(homes.Copilot, "hooks", "agent-bridge.json") : Path.Combine(homes.Claude, "settings.json");
        if (agent == "codex")
        {
            executable = locator.Find(Launchers.Find("codex")!, LaunchSettings().Agent("codex"))
                ?? throw new InvalidOperationException("Codex is unavailable; its plugin and ownership record were preserved");
            present = await CheckMarketplaceAsync(executable, owned: true, ct);
        }
        else
        {
            before = MigrationRecord.Hash(path);
            if (before is not null) { root = Read(path); Unregister(root, agent); }
        }
        var instructions = ManagedInstructions.Plan(Instructions(agent), profile, removing: true);
        var mcp = agent == "copilot" ? McpPlan(false) : null;
        var original = agent == "claude" && root is not null ? ClaudeOriginal(root, output) : null;
        Preflight(agent, removing: true);
        output.WriteLine($"{(dryRun ? "Would remove" : "Removing")} only {agent} hooks owned by {profile}.");
        if (dryRun) { return; }
        // Clear completion before the first cleanup step: a removal that fails or is cancelled
        // part way (plugin removed but not its marketplace, instructions left behind) must read
        // as incomplete and keep ownership for Repair, not as a completed setup. Preflight just
        // verified, under the lock, that this record is this profile's own.
        var owner = Path.Combine(Home(agent), OwnerFile);
        var incomplete = Bytes(new JsonObject { ["version"] = 1, ["profile"] = profile });
        DurableFile.Replace(owner, incomplete, MigrationRecord.Hash(owner));
        // A person removing Copilot's setup removes slipgates with it; a later setup without the MCP tick must not bring it back at serve start.
        if (agent == "copilot") { SetMcpOptOut("the person removed Copilot's setup"); }
        mcp?.Apply(output);
        if (agent == "codex")
        {
            if (present)
            {
                await RunCodexAsync(executable!, ["plugin", "remove", $"{Marketplace}@{Marketplace}"], ct);
                await RunCodexAsync(executable!, ["plugin", "marketplace", "remove", Marketplace], ct);
            }
        }
        else if (root is not null)
        {
            if (agent == "copilot" && root.All(p => p.Key == "version")) { DurableFile.Remove(path, before); }
            else { DurableFile.Replace(path, original ?? Bytes(root), before); }
        }
        instructions.Apply(InstructionBackup(agent));
        // Ownership goes only after every cleanup step succeeded. A dedicated Copilot file with
        // somebody else's additions must remain attributable, otherwise reinstall would have to
        // claim an unowned file or permanently refuse it; its record stays without completion.
        if (agent != "copilot" || !File.Exists(path)) { DurableFile.Remove(owner, MigrationRecord.Hash(incomplete)); }
        // Keep the private runtime and binary: sessions already open retain their commands.
        output.WriteLine("Removed. Existing sessions keep their hooks until they end; other settings and Codex hook trust were left alone.");
    }

    // The first original settings, byte for byte (comments and formatting included), when
    // the settings without our hooks still parse to exactly what they held; otherwise null,
    // and removal rewrites the current settings without our hooks. A missing backup is not
    // proof that setup created the file, so the file is never deleted. Only a backup that
    // is actually absent is skipped quietly: File.Exists is also false for a directory or
    // a path it may not inspect, which must warn like any other unreadable backup.
    byte[]? ClaudeOriginal(JsonObject remaining, TextWriter output)
    {
        var backup = Path.Combine(HookFolder, "backups", "claude-settings.json");
        try
        {
            var original = File.ReadAllBytes(backup);
            return JsonNode.DeepEquals(Parse(backup, original), remaining) ? original : null;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        // ArgumentException: duplicate property names parse but throw when DeepEquals reads them.
        catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            output.WriteLine($"Warning: {backup} is unreadable ({e.Message}); the original settings cannot be restored, so only the owned hooks are removed from the current settings.");
            return null;
        }
    }

    static FileStream Lock(string profile)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(profile)!);
        return new FileStream(Path.Combine(Path.GetDirectoryName(profile)!, "migration.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    CopilotMcpRegistration McpPlan(bool enabled, bool refreshOnly = false)
    {
        var executable = Path.Combine(Path.GetDirectoryName(hookSource)!, "agent-bridge-host.exe");
        if (enabled && !AgentBridge.Host.Lite.LiteKill.IsOn(profile))
            throw new InvalidOperationException("Turn on agent messaging before setting up its MCP server.");
        if (enabled && !File.Exists(executable))
            throw new InvalidOperationException("The native MCP server is missing beside the hook; reinstall the app.");
        var command = enabled ? Mcp() : McpCommand.Direct(executable);
        return CopilotMcpRegistration.Plan(homes.Copilot, profile, command.Command, enabled, refreshOnly, args: command.Args, direct: executable);
    }

    McpCommand? mcp;

    // Why the last MCP command was the host itself in an installed host's shim's place; null when it was not.
    internal string? McpShimProblem { get; private set; }

    // Where each such reason is said as it happens (the host's log, or setup's stderr), so setup at any time is logged, not only startup.
    internal Action<string>? McpLog { get; set; }

    // Prepares this host's runtime copy for the shim's pointer (McpShimStage.RuntimeCopy; a test replaces it).
    internal Func<string, Action<string>, string?> RuntimeCopier { get; set; } = McpShimStage.RuntimeCopy;

    // The command agents' CLIs run as this profile's MCP server (McpShimStage): the host itself unless config.json's mcp.shim is true (it is
    // off by default; read each time), though the shim is still staged so its pointer follows this host for any registration still on it.
    internal McpCommand Mcp()
    {
        McpShimProblem = null;
        var command = Staged();
        if (HostSettings.Load(profile).Settings.McpShim) { return command; }
        McpShimProblem = $"[{McpShimStage.DirectCode}] mcp.shim is not true in config.json (it is off by default), so the host is registered as its own MCP server";
        McpLog?.Invoke(McpShimProblem);
        return McpCommand.Direct(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(hookSource))!, "agent-bridge-host.exe"));
    }

    // A staged shim is kept for the host's life (its files do not change under it); a fallback is not, so the next use tries again.
    McpCommand Staged()
    {
        if (mcp is not null) { return mcp; }
        McpShimProblem = null;
        // What keeps an older copy is what the agents' configs name now, not only what the ownership records remember
        // (#8397): after one update Claude's config still ran a copy no record named, the copy was removed, and every
        // Claude session's MCP server failed to start for a day with nothing saying so. A config that cannot be read
        // may name any copy, so nothing is removed then.
        var folder = Path.GetDirectoryName(Path.GetFullPath(hookSource))!;
        Action<string> log = problem => { McpShimProblem = problem; McpLog?.Invoke(problem); };
        var runtimeSaid = false;
        Action<string> said = line => { runtimeSaid = true; McpLog?.Invoke(line); };
        var command = McpShimStage.Prepare(profile, folder,
            new[] { "copilot", "claude", "codex" }.Select(agent => OwnershipText(Path.Combine(Home(agent), "agent-bridge-mcp.json")))
                .Concat(McpConfigs().Select(OwnershipText)),
            log, () => RuntimeCopier(folder, said), said);
        // A runtime copy that could not be prepared or hashed is not kept either, so the next use tries it again (#8713 review).
        if (McpShimProblem is null && !runtimeSaid) { mcp = command; }
        return command;
    }

    // At serve start: a profile whose registrations ever used the shim gets this host in the shim's pointer, whichever agent registered it.
    internal void RefreshMcpPointer()
    {
        if (Directory.Exists(Path.Combine(Runtime, "mcp"))) { _ = Staged(); }
    }

    // Every file an agent's CLI reads this profile's MCP entry from.
    string[] McpConfigs() => [Path.Combine(homes.Copilot, "mcp-config.json"),
        UsageOptions.ClaudeAccountFor(homes.Claude, homes.ClaudeConfigDirExplicit), Path.Combine(homes.Codex, "config.toml")];

    // The fixed code every serve-start repair line starts with.
    internal const string ReconcileMcpCode = "mcp-reconcile";
    readonly HashSet<string> mcpSaid = new(StringComparer.Ordinal);

    // At serve start, after the shim is staged (#8397): each agent's slipgates entry that is this profile's (by its
    // ownership record, or by its shape: CopilotMcpRegistration.OursByShape) is brought to the command this host
    // registers now, keeping every other key. Before, only Copilot's was refreshed ("Claude's and Codex's are refreshed
    // only at setup"), so an update that changed the shim left Claude's entry on a path that no longer existed. Each
    // agent is tried on its own, so one config that cannot be read or is not ours never stops another's repair. A
    // config another program rewrites meanwhile (Claude Code rewrites its own often) is read again and retried; one
    // that does not parse is never written. Nothing is registered or removed here, and Codex's entry is its CLI's to
    // write, so it is only kept working: the copy it names is never swept. Returns the lines to log, each cause once
    // in this host's life.
    internal IReadOnlyList<string> ReconcileMcp()
    {
        var lines = new List<string>();
        using var held = Lock(profile);
        if (active() is not null) { return lines; }
        var host = Path.Combine(Path.GetDirectoryName(hookSource)!, "agent-bridge-host.exe");
        foreach (var agent in new[] { "copilot", "claude" })
        {
            var config = agent == "copilot" ? Path.Combine(homes.Copilot, "mcp-config.json") : UsageOptions.ClaudeAccountFor(homes.Claude, homes.ClaudeConfigDirExplicit);
            string? line = null;
            // A Claude config with no entry at all is said, never filled in (#8542): an owned entry that is gone may have
            // been taken out by hand (CopilotMcpRegistration.OwnedEntryRemoved), and registering is setup's, with consent.
            // Only while messaging is on: off, no agent has a mailbox to miss.
            if (agent == "claude" && AgentBridge.Host.Lite.LiteKill.IsOn(profile) && CopilotMcpRegistration.LacksEntry(config))
            {
                line = $"[{ReconcileMcpCode}] claude: {config} has no slipgates entry, so Claude sessions have no {Product.Name}"
                    + " mailbox until setup registers it";
                if (mcpSaid.Add(line)) { lines.Add(line); }
                continue;
            }
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    // Copilot's entry goes when messaging is off (MessagingMcp), so it is only repaired while it is on.
                    if (agent == "copilot" && !AgentBridge.Host.Lite.LiteKill.IsOn(profile)) { break; }
                    var command = Mcp();
                    CopilotMcpRegistration Planned() => CopilotMcpRegistration.Plan(Home(agent), profile, command.Command, true,
                        configPath: agent == "copilot" ? null : config, args: command.Args, direct: host, repairOnly: true);
                    var plan = Planned();
                    if (plan.Notice is null)
                    {
                        // Nothing to repair or say, but a current entry ours by shape still gets its ownership record.
                        if (plan.RecordOnly) { plan.Apply(); }
                        break;
                    }
                    plan.Apply();
                    // Read again: a writer that replaced the file between the write and now would have put the old entry back.
                    if (Planned().Notice is not null) { throw new DurableFile.ChangedMeanwhileException(config); }
                    line = CopilotMcpRegistration.Runs(config, command.Command, command.Args)
                        ? $"[{ReconcileMcpCode}] {agent}: slipgates in {config} now runs {command.Command}"
                        : $"[{ReconcileMcpCode}] {agent}: slipgates in {config} was repaired, then the file was rewritten without it;"
                            + " the agent has no slipgates MCP server until setup registers it again";
                    break;
                }
                catch (IOException) when (attempt < 4) { Thread.Sleep(150 * attempt); }
                catch (Exception e) when (e is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
                {
                    line = $"[{ReconcileMcpCode}] {agent}: slipgates in {config} was left as it is: {e.Message}";
                    break;
                }
            }
            if (line is not null && mcpSaid.Add(line)) { lines.Add(line); }
        }
        return lines;
    }

    // An MCP ownership record's text: empty when there is none, null when there may be one that cannot be read.
    static string? OwnershipText(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    internal AgentMcpRegistrationNotice? MessagingMcp(bool enabled, bool ownedOnly = false)
    {
        McpRegistration = null;
        if (ownedOnly)
        {
            try { _ = File.GetAttributes(Path.Combine(homes.Copilot, "agent-bridge-mcp.json")); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }
        using var held = Lock(profile);
        if (active() is { } why) { throw new InvalidOperationException($"MCP setup is unavailable while this host is read-only: {why}"); }
        // Turning messaging off removes the host's entry without an opt-out, but an owned entry the person had already
        // taken out by hand is their choice: record it before the claim goes, so serve start does not add it back.
        if (!enabled && OwnedEntryRemovedByHand()) { SetMcpOptOut("the person removed the slipgates entry the host registered"); }
        var plan = McpPlan(enabled, refreshOnly: ownedOnly);
        plan.Apply();
        // A person's own press (Settings messaging on, with its confirm) is a fresh consent: it clears an earlier opt-out.
        if (enabled && !ownedOnly) { ClearMcpOptOut(); }
        return McpRegistration = plan.Notice;
    }

    // The fixed code the serve-start registration's one log line starts with (Chief, Dec 15).
    internal const string AutoMcpCode = "mcp-auto-register";
    // Written when the person removed the slipgates entry the host registered, or removed Copilot's setup; while it is
    // there the serve-start registration never adds slipgates again. Only a person's own registration clears it.
    string McpOptOut => Path.Combine(profile, "mcp-optout.json");
    void ClearMcpOptOut()
    {
        if (File.Exists(McpOptOut)) { File.Delete(McpOptOut); }
    }
    void SetMcpOptOut(string why)
    {
        if (!File.Exists(McpOptOut)) { DurableFile.Replace(McpOptOut, Bytes(new JsonObject { ["version"] = 1, ["why"] = why, ["at"] = DateTimeOffset.UtcNow.ToString("O") }), null); }
    }

    // At serve start: with agent messaging on and Copilot set up for this profile, the host registers slipgates as
    // Copilot's MCP server itself, so no person has to press anything for their agents to message (Chief, Dec 15). It
    // never writes over a foreign or edited entry (the plan refuses one), never re-adds an entry the person removed
    // (McpOptOut), and registers what Mcp() says: the shim, or the host itself while mcp.shim is false. Returns the one
    // line to log, starting with [mcp-auto-register], or null when there is nothing to say (already owned, messaging
    // off, Copilot not set up).
    internal string? AutoRegisterMcp()
    {
        using var held = Lock(profile);
        if (active() is not null) { return null; }
        var config = Path.Combine(homes.Copilot, "mcp-config.json");
        try
        {
            // Whatever messaging and setup now say, an owned entry the person took out is their choice: remember it
            // first, so a failure part way leaves the ownership record and the next start tries again, then drop the
            // host's claim.
            if (OwnedEntryRemovedByHand())
            {
                SetMcpOptOut("the person removed the slipgates entry the host registered");
                McpPlan(false).Apply();
                return $"[{AutoMcpCode}] slipgates was removed from {config} by hand, so it is not added again; turning agent messaging on in Settings registers it";
            }
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            return $"[{AutoMcpCode}] could not record that slipgates was removed by hand: {e.Message}";
        }
        if (!AgentBridge.Host.Lite.LiteKill.IsOn(profile)) { return null; }
        var copilotOwner = Path.Combine(homes.Copilot, OwnerFile);
        try
        {
            var setup = File.Exists(copilotOwner) ? Read(copilotOwner) : null;
            if (setup is null || (bool?)setup["setupCompleted"] != true || (string?)setup["profile"] is not { } owner || !Same(owner, profile)) { return null; }
        }
        // A record this cannot read or validate is not "set up": leave it to the person's own setup or repair.
        catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException or FormatException
            or ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException) { return null; }
        try
        {
            if (File.Exists(Path.Combine(homes.Copilot, "agent-bridge-mcp.json"))) { return null; }
            if (File.Exists(McpOptOut)) { return $"[{AutoMcpCode}] not registered: the person removed slipgates earlier ({McpOptOut}); turning agent messaging on in Settings registers it"; }
            var plan = McpPlan(true);
            plan.Apply();
            McpRegistration = plan.Notice;
            return $"[{AutoMcpCode}] slipgates registered as Copilot's MCP server in {config}, running {Mcp().Command}, as agent messaging is on";
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            return $"[{AutoMcpCode}] not registered: {e.Message}";
        }
    }

    bool OwnedEntryRemovedByHand() => CopilotMcpRegistration.OwnedEntryRemoved(homes.Copilot, profile);

    public static void Refresh(string profile, string source)
    {
        using var held = Lock(profile);
        RefreshFiles(profile, source);
    }

    static void RefreshFiles(string profile, string source)
    {
        var folder = Path.Combine(profile, "hooks");
        var hook = Path.Combine(folder, "agent-bridge-host-hook.exe");
        Directory.CreateDirectory(folder);
        Migrator.RecoverHook(hook);
        if (MigrationRecord.Hash(hook) != MigrationRecord.Hash(source))
        {
            Migrator.CopyHook(source, hook);
        }
        // The pipe and the host image let Claude's permission hook prove the pipe's server is this host before it asks (#1003 C2).
        Write(Path.Combine(folder, HookRunner.PointerFile), new JsonObject
        {
            ["version"] = 1,
            ["runtimeRoot"] = Path.Combine(profile, "runtime"),
            ["pipe"] = LocalEndpoint.For(profile).Address,
            ["host"] = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(source))!, "agent-bridge-host.exe"),
        });
    }

    void Register(JsonObject root, string agent)
    {
        Unregister(root, agent);
        if (agent == "copilot") { root["version"] = 1; }
        var hooks = Object(root, "hooks");
        if (agent == "copilot")
        {
            Add(hooks, "preToolUse", new JsonObject { ["type"] = "command", ["matcher"] = "ask_user", ["timeoutSec"] = 120, ["exec"] = Hook, ["args"] = new JsonArray("copilot", "ask_user") });
            Add(hooks, "agentStop", new JsonObject { ["type"] = "command", ["timeoutSec"] = 30, ["exec"] = Hook, ["args"] = new JsonArray("copilot", "agent_stop") });
            Add(hooks, "notification", new JsonObject { ["type"] = "command", ["matcher"] = "permission_prompt", ["timeoutSec"] = 15, ["exec"] = Hook, ["args"] = new JsonArray("copilot", "permission") });
        }
        else
        {
            foreach (var (name, matcher, hook, timeout) in new (string, string, string, int)[]
            {
                ("PreToolUse", "AskUserQuestion", "ask", 30), ("Notification", "", "notification", 30),
                ("Stop", "", "stop", 30), ("SessionStart", "", "register", 15), ("UserPromptSubmit", "", "register", 15),
            }.Concat(ClaudeApprovalOn() ? [("PermissionRequest", "", HookRunner.ClaudePermissionHook, (int)ClaudeApproval.HookTimeout.TotalSeconds)] : []))
            {
                Add(hooks, name, new JsonObject { ["matcher"] = matcher, ["hooks"] = new JsonArray(new JsonObject
                {
                    ["type"] = "command", ["command"] = ClaudeCommand(hook), ["timeout"] = timeout,
                }) });
            }
        }
    }

    void Unregister(JsonObject root, string agent)
    {
        if (agent == "claude") { ValidateClaudeHooks(root); }
        if (root["hooks"] is null) { return; }
        var hooks = Object(root, "hooks");
        foreach (var (name, value) in hooks.ToList())
        {
            if (value is not JsonArray entries) { throw new InvalidDataException($"hooks.{name} is not an array; it was left alone"); }
            foreach (var entry in entries.OfType<JsonObject>().ToList())
            {
                if (agent == "copilot")
                {
                    if ((string?)entry["exec"] is { } exec && Same(exec, Hook)) { entries.Remove(entry); }
                }
                else if (entry["hooks"] is JsonArray inner)
                {
                    foreach (var hook in inner.OfType<JsonObject>().ToList())
                    {
                        if ((string?)hook["command"] is { } command && OwnedClaudeCommand(command)) { inner.Remove(hook); }
                    }
                    if (inner.Count == 0) { entries.Remove(entry); }
                }
            }
            if (entries.Count == 0) { hooks.Remove(name); }
        }
        if (hooks.Count == 0) { root.Remove("hooks"); }
    }

    static JsonObject Object(JsonObject parent, string key)
    {
        if (parent[key] is null) { parent[key] = new JsonObject(); }
        return parent[key] as JsonObject ?? throw new InvalidDataException($"{key} is not an object; it was left alone");
    }

    string ClaudeCommand(string name) => $"'{Hook.Replace("'", "'\\''")}' claude {name}";

    // #1003 C2: Claude's PermissionRequest is held for a person's answer only with permissions.claudeApproval on (Windows, where the hook proves the
    // host); set up again after changing it. Off, the hook is not registered, and a set up removes one registered before.
    bool ClaudeApprovalOn() => OperatingSystem.IsWindows() && HostSettings.Load(profile).Settings is { ClaudeApproval: true, ReadOnly: false };

    bool OwnedClaudeCommand(string command) => new[] { "ask", "notification", "stop", "register", HookRunner.ClaudePermissionHook }
        .Any(n => string.Equals(command, ClaudeCommand(n), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            || string.Equals(command, $"\"{Hook}\" claude {n}", OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));

    static void ValidateClaudeHooks(JsonObject root)
    {
        if (!root.TryGetPropertyValue("hooks", out var value)) { return; }
        if (value is not JsonObject hooks) { throw new InvalidDataException("hooks is not an object; it was left alone"); }
        foreach (var (name, groups) in hooks)
        {
            if (groups is not JsonArray entries) { throw new InvalidDataException($"hooks.{name} is not an array; it was left alone"); }
            for (var i = 0; i < entries.Count; i++)
            {
                if (entries[i] is not JsonObject group) { throw new InvalidDataException($"hooks.{name}[{i}] is not an object; it was left alone"); }
                if (group["hooks"] is not JsonArray inner) { throw new InvalidDataException($"hooks.{name}[{i}].hooks is not an array; it was left alone"); }
                if (inner.Any(h => h is not JsonObject)) { throw new InvalidDataException($"hooks.{name}[{i}].hooks contains a non-object hook; it was left alone"); }
            }
        }
    }

    bool HasBridgeCommands(JsonObject root, bool owned = false)
    {
        ValidateClaudeHooks(root);
        if (root["hooks"] is not JsonObject hooks) { return false; }
        return hooks.Select(p => p.Value).OfType<JsonArray>().SelectMany(a => a.OfType<JsonObject>())
            .Select(g => g["hooks"]).OfType<JsonArray>().SelectMany(a => a.OfType<JsonObject>())
            .Select(h => h["command"]).OfType<JsonValue>()
            .Any(v => v.TryGetValue<string>(out var command) && (!owned || !OwnedClaudeCommand(command)) && (
                command.Contains("agent-bridge", StringComparison.OrdinalIgnoreCase)
                || command.Contains("ha-bridge", StringComparison.OrdinalIgnoreCase)));
    }

    static void Add(JsonObject hooks, string name, JsonObject entry)
    {
        if (hooks[name] is null) { hooks[name] = new JsonArray(); }
        if (hooks[name] is not JsonArray entries) { throw new InvalidDataException($"hooks.{name} is not an array; it was left alone"); }
        entries.Add(entry);
    }

    async Task CheckUnselectedCodexAsync(string agent, CancellationToken ct)
    {
        if (agent == "codex" || !Directory.Exists(homes.Codex)) { return; }
        var executable = locator.Find(Launchers.Find("codex")!, LaunchSettings().Agent("codex"))
            ?? throw new InvalidOperationException("Codex is unavailable; the existing Codex home cannot be checked for legacy bridge marketplaces; no hooks were changed");
        await MarketplacesAsync(executable, ct);
    }

    async Task<JsonArray> MarketplacesAsync(string executable, CancellationToken ct)
    {
        var text = await RunCodexAsync(executable, ["plugin", "marketplace", "list", "--json"], ct);
        var listing = JsonNode.Parse(text) as JsonObject;
        if (listing?["marketplaces"] is not JsonArray marketplaces) { throw new InvalidDataException("Codex returned an unreadable marketplace list; nothing was registered"); }
        if (marketplaces.OfType<JsonObject>().Any(m => string.Equals((string?)m["name"], "agent-ha-bridge", StringComparison.OrdinalIgnoreCase)
            || string.Equals((string?)m["name"], "copilot-ha-bridge", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Codex retains a legacy bridge marketplace; use Migrate; it was left alone");
        }
        return marketplaces;
    }

    async Task<bool> CheckMarketplaceAsync(string executable, bool owned, CancellationToken ct)
    {
        var marketplaces = await MarketplacesAsync(executable, ct);
        var matches = marketplaces.OfType<JsonObject>().Where(m => (string?)m["name"] == Marketplace).ToList();
        if (matches.Count > 1 || (matches.Count == 1 && (!owned || (string?)matches[0]["root"] is not { } root || !Same(root, CodexMarketplace))))
        {
            throw new InvalidOperationException("the Codex agent-bridge marketplace belongs to another installation; it was left alone");
        }
        return matches.Count == 1;
    }

    async Task<string> RunCodexAsync(string executable, IReadOnlyList<string> args, CancellationToken ct)
    {
        var result = await codex.RunAsync(executable, args, TimeSpan.FromSeconds(30), ct);
        if (!result.Ran || result.TimedOut || result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Codex {string.Join(' ', args)} failed ({(result.TimedOut ? "timed out" : $"exit {result.ExitCode}")}); the hook operation is incomplete; fix the Codex installation and retry");
        }
        return result.Output;
    }

    void WriteCodexPlugin()
    {
        var plugin = Path.Combine(CodexMarketplace, "plugins", Marketplace);
        Write(Path.Combine(plugin, ".codex-plugin", "plugin.json"), new JsonObject
        {
            ["name"] = Marketplace, ["version"] = "1.0.0", ["description"] = $"{Product.Name} hooks", ["hooks"] = "./hooks.json",
        });
        var hooks = new JsonObject();
        foreach (var name in new[] { "SessionStart", "UserPromptSubmit", "PermissionRequest", "PreToolUse", "Stop", "SessionEnd" })
        {
            Add(hooks, name, new JsonObject { ["hooks"] = new JsonArray(new JsonObject
            {
                ["type"] = "command", ["command"] = $"{Hook} codex hook", ["timeout"] = name == "SessionEnd" ? 3 : 20,
            }) });
        }
        Write(Path.Combine(plugin, "hooks.json"), new JsonObject { ["description"] = Product.Name, ["hooks"] = hooks });
        Write(Path.Combine(CodexMarketplace, ".agents", "plugins", "marketplace.json"), new JsonObject
        {
            ["name"] = Marketplace, ["interface"] = new JsonObject { ["displayName"] = Product.Name },
            ["plugins"] = new JsonArray(new JsonObject
            {
                ["name"] = Marketplace, ["source"] = new JsonObject { ["source"] = "local", ["path"] = "./plugins/agent-bridge" },
                ["policy"] = new JsonObject { ["installation"] = "AVAILABLE", ["authentication"] = "ON_USE" }, ["category"] = "Productivity",
            }),
        });
    }
}
