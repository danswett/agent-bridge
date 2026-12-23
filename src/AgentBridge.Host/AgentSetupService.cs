using AgentBridge.Local;

namespace AgentBridge.Host;

// Shared by Settings and first-run; the local pipe checks the person's app before reaching here.
public sealed class AgentSetupService(StandaloneHooks hooks, Func<string?> readOnly, CancellationToken stopping = default)
{
    readonly SemaphoreSlim mutations = new(1, 1);
    int restartRequired;

    public bool RestartRequired => Volatile.Read(ref restartRequired) != 0;
    public AgentMcpRegistrationNotice? McpRegistration { get; private set; }
    public event Action? Changed;

    public AgentMcpRegistrationNotice? MessagingMcp(bool enabled, bool ownedOnly = false)
    {
        mutations.Wait(stopping);
        try
        {
            McpRegistration = null;
            if (readOnly() is { } why)
            {
                if (ownedOnly) { return null; }
                throw new InvalidOperationException($"MCP setup is unavailable while this host is read-only: {why}");
            }
            return McpRegistration = hooks.MessagingMcp(enabled, ownedOnly);
        }
        finally { mutations.Release(); }
    }

    public string? AutoRegisterMcp()
    {
        mutations.Wait(stopping);
        try
        {
            if (readOnly() is not null) { return null; }
            var line = hooks.AutoRegisterMcp();
            McpRegistration = hooks.McpRegistration;
            return line;
        }
        finally { mutations.Release(); }
    }

    public IReadOnlyList<string> ReconcileMcp()
    {
        mutations.Wait(stopping);
        try { return readOnly() is null ? hooks.ReconcileMcp() : []; }
        finally { mutations.Release(); }
    }

    public async Task<AgentSetupResult> ApplyAsync(AgentSetupRequest request)
    {
        var agent = request.Agent == "agency" ? "copilot" : request.Agent;
        if (agent is not ("copilot" or "claude" or "codex")) { throw new ArgumentException("Choose copilot (also Agency), claude or codex."); }
        if (request.Action is not ("install" or "remove")) { throw new ArgumentException("Choose install (also repair) or remove."); }
        if (request.RegisterMcp && request.Action != "install") { throw new ArgumentException("MCP registration is available only during setup or repair."); }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        await mutations.WaitAsync(limit.Token);
        try
        {
            McpRegistration = null;
            limit.Token.ThrowIfCancellationRequested();
            if (readOnly() is { } why) { throw new InvalidOperationException($"Agent setup is unavailable while this host is read-only: {why}"); }
            using var output = new StringWriter();
            using var error = new StringWriter();
            // Even a failed operation may have saved ownership or registrations. A host restart
            // is never automatic, and failure is never reported as a successful connection.
            var restartWasRequired = RestartRequired;
            Volatile.Write(ref restartRequired, 1);
            var code = await HookCommands.RunSetupAsync(hooks, [agent], request.Action == "install",
                dryRun: false, output, error, limit.Token, registerMcp: request.RegisterMcp);
            // Only a completed migrated Codex add can avoid a new restart; it cannot clear
            // a restart already needed by an earlier operation, including a partial failure.
            if (code == 0 && !restartWasRequired && agent == "codex" && request.Action == "install" && hooks.UsesMigratedHook)
            {
                Volatile.Write(ref restartRequired, 0);
            }
            McpRegistration = hooks.McpRegistration;
            return new AgentSetupResult(code == 0, output.ToString() + error.ToString(), RestartRequired, McpRegistration);
        }
        finally
        {
            mutations.Release();
            Changed?.Invoke();
        }
    }
}
