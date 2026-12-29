namespace AgentBridge.Host.Core;

// A permission prompt the host holds (ClaudeApprovalBroker): the id it is listed under, new for each registration, the exact text
// shown, already escaped, with where its escapes are, and when it was asked.
public sealed record HeldApproval(string Id, string Shown, IReadOnlyList<(int Start, int Length)> Marks, DateTimeOffset At);

// Where the agents keep their state, and how hard the host looks at it. Every root is
// explicit so tests (and a host serving another user's profile) never touch the real
// ~/.copilot, ~/.claude or ~/.codex by accident.
public sealed class SessionSourceOptions
{
    // ~/.copilot: session-state/<id>/ with events.jsonl, workspace.yaml and inuse.<pid>.lock.
    public required string CopilotHome { get; init; }

    // ~/.claude: projects/<slug>/<id>.jsonl.
    public required string ClaudeHome { get; init; }
    public bool? ClaudeConfigDirExplicit { get; init; }

    // ~/.codex: sessions/<yyyy>/<MM>/<dd>/rollout-*-<id>.jsonl.
    public required string CodexHome { get; init; }

    // Directories holding the <id>.json registrations agent-ha-bridge's Claude hooks write.
    // Each is listed itself and never its parent: the hook spool is a sibling of these
    // and must never even be enumerated.
    public IReadOnlyList<string> ClaudeRegistrationRoots { get; init; } = [];

    // The same for Codex, which also keeps <id>.approval.json markers there.
    public IReadOnlyList<string> CodexRegistrationRoots { get; init; } = [];

    // The folders profile folders live in (Identity.DefaultRoot, and a serving host's own parent):
    // a host's usage probe runs in <root>/<profile>/usage-probe, which is how one is told from a
    // session where ps has flattened its command line (#200). None: only its exact options tell.
    public IReadOnlyList<string> UsageProbeRoots { get; init; } = [];

    // Active reconciliation: while a discovery hold exists, for 30 seconds after a watcher wake
    // or observed process exit, and while any session is working, has background work, or is
    // not settled under watch (no file watcher, or its process's exit not heard by WatchExit).
    // Otherwise, quiet sources reconcile every 15 seconds to recover dropped watcher events.
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    // Hears a session's process (pid, start) end and calls back, returning what stops listening;
    // null when it cannot. Null itself (off Windows): every session is polled at PollInterval.
    public Func<int, DateTimeOffset?, Action, IDisposable?>? WatchExit { get; init; } = Processes.ProcessExitWatch.Default;

    // At most one upsert per session per interval; the latest state always follows.
    public TimeSpan CoalesceInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    public bool UseFileSystemWatcher { get; init; } = true;

    // The Not responding watchdog (#800, 6646501884 §1): a session still working whose transcript
    // has had no event of any kind for this long, or for NotRespondingBusyAfter while a tool, a
    // delegate or a background shell is running (a build or a CI watch can be quiet that long).
    public TimeSpan NotRespondingAfter { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan NotRespondingBusyAfter { get; init; } = TimeSpan.FromMinutes(30);

    // Where discovery says what holds it and what it carried on without. Null: nowhere.
    public Action<string>? Log { get; init; }

    // Process-generation resume guards across restarts (#147), never host-bound roster membership.
    // Legacy unbound sources may restore rows; a host-bound source only restores discovery holds.
    public string? StateFile { get; init; }

    // Copilot assistant text receipts, only persisted by a serving host.
    public string? AssistantMessageJournalFile { get; init; }

    // Runs between reading a registration and checking it did not change meanwhile, so a test
    // can change it there. Null outside tests.
    public Action<string>? AfterRegistrationRead { get; init; }

    // Runs before a session's tracker reads it, by the session's id, so a test can fail that read. Null outside tests.
    internal Action<string>? BeforeTrackerUpdate { get; init; }

    // The host's permissions.remoteApproval: whether Copilot's permission prompts are offered
    // to other devices to approve or deny. Off, they show as answered only at the machine.
    public bool CopilotRemoteApproval { get; init; } = true;

    // The host's permissions.escapedApproval (#803): how Approve is given for an approval the host
    // escaped anything in, EscapedApproval.Confirm or .Machine, said on each as EscapedText.Approve.
    public string EscapedApproval { get; init; } = AgentBridge.Protocol.EscapedApproval.Confirm;

    // permissions.claudeApproval (#1003 C1): the Claude permission prompt the host itself holds for a session, if any. It is listed
    // answerable under its own id, ahead of the hook's mirror, and answered through the host's broker, never typed. Null: off.
    public Func<string, HeldApproval?>? ClaudeApprovals { get; init; }

    // The agents a person's device may sign in again on this machine (#972): the host's
    // permissions.phoneSignIn, for the agents it has a sign-in adapter for. Their signInNeeded
    // attention says signIn phone. None by default, when nothing claims a phone sign-in.
    public IReadOnlyCollection<AgentBridge.Protocol.AgentKind> PhoneSignIn { get; init; } = [];

    // And whether any device can do it now (#972 slice 2): one the machine's person-device roster
    // pins. With nobody pinned no attention says phone either, so no client offers a Sign in that
    // every device would be refused. Nobody by default.
    public Func<bool> PhoneSignInPinned { get; init; } = () => false;

    // On first sight only this much of the end of a transcript is parsed. The rest is
    // skimmed for counts and the first user message, never parsed as JSON wholesale:
    // a Copilot events.jsonl of 18 MB is ordinary and some reach hundreds.
    public long InitialTailBytes { get; init; } = 4 * 1024 * 1024;

    // A skim stops after this many bytes. Beyond it, counts (turns, compactions) start
    // from what the tail shows rather than costing seconds at startup.
    public long MaxSkimBytes { get; init; } = 512L * 1024 * 1024;

    // A single transcript line longer than this is skipped rather than buffered. Tool
    // results can be megabytes; nothing the host shows needs a line this long.
    public int MaxLineBytes { get; init; } = 32 * 1024 * 1024;

    // Where the key that seals session.history's cursors is kept (docs/protocol/v1-history.md, The
    // cursor), so a client's cursor outlives the host's restarts. Null: a key for this run only.
    public string? HistoryKeyFile { get; init; }

    // How hard one session.history request may look; tests make them small.
    internal Conversation.HistoryBudgets HistoryBudgets { get; init; } = new();

    // The defaults for the current user, as each agent resolves them: COPILOT_HOME,
    // CLAUDE_CONFIG_DIR and CODEX_HOME when set, else the dot folder in the profile. The
    // registration roots are agent-ha-bridge's: its runtime folder for an installation
    // with metadata, and the temp folder for a legacy one. Both are read when present.
    public static SessionSourceOptions ForCurrentUser()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var claudeConfigDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        string Root(string variable, string folder) =>
            Environment.GetEnvironmentVariable(variable) is { Length: > 0 } set ? set : Path.Combine(home, folder);

        var runtime = Path.Combine(home, ".agent-ha-bridge", "runtime");
        var temp = Path.GetTempPath();
        return new SessionSourceOptions
        {
            CopilotHome = Root("COPILOT_HOME", ".copilot"),
            ClaudeHome = claudeConfigDir is { Length: > 0 } ? claudeConfigDir : Path.Combine(home, ".claude"),
            ClaudeConfigDirExplicit = claudeConfigDir is { Length: > 0 },
            CodexHome = Root("CODEX_HOME", ".codex"),
            ClaudeRegistrationRoots = [Path.Combine(runtime, "agent-bridge-claude"), Path.Combine(temp, "agent-bridge-claude")],
            CodexRegistrationRoots = [Path.Combine(runtime, "agent-bridge-codex"), Path.Combine(temp, "agent-bridge-codex")],
        };
    }
}
