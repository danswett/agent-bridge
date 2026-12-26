namespace AgentBridge.Local;

// The host starts with no CLR profiler or startup-hook variables (#10181, claude-approval-channel.md
// "Threat model and non-goals"): a launcher or switch scrubs them so an inherited one cannot load
// code into the host that answers approvals. Code already inside a running host is a non-goal.
public static class HostEnvironment
{
    public static bool IsInjectionVariable(string key) =>
        key.StartsWith("CORECLR_", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("COR_", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("COMPlus_", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("DOTNET_PROFILER", StringComparison.OrdinalIgnoreCase)
        || key.Equals("DOTNET_STARTUP_HOOKS", StringComparison.OrdinalIgnoreCase)
        || key.Equals("DOTNET_ENABLE_PROFILING", StringComparison.OrdinalIgnoreCase);

    public static void Scrub(IDictionary<string, string?> environment)
    {
        foreach (var key in environment.Keys.Where(IsInjectionVariable).ToList()) { environment.Remove(key); }
    }

    public static void ScrubProcess()
    {
        var keys = Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(IsInjectionVariable).ToList();
        foreach (var key in keys) { Environment.SetEnvironmentVariable(key, null); }
    }
}
