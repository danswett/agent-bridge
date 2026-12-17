using System.Security;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal sealed record PathHealth(int ProcessLength, int? RegistryLength, int ForeignTools, bool ReadFailed = false)
{
    public bool Overflow => ProcessLength > 30000 || RegistryLength > 30000 || ForeignTools > 0;
    public DiagnosticsPathState State => Overflow ? DiagnosticsPathState.Overflow
        : ReadFailed ? DiagnosticsPathState.Unavailable : DiagnosticsPathState.Clear;
    public string Summary => $"{(Overflow ? "PATH overflow" : ReadFailed ? "PATH check unavailable" : "PATH check")}: "
        + $"process length {ProcessLength}, registry length {RegistryLength?.ToString() ?? "not available"}, foreign .dotnet\\tools entries {ForeignTools}"
        + (ReadFailed ? "; registry check unavailable" : "") + ".";
    public string? Warning => State == DiagnosticsPathState.Clear ? null : Summary
        + " Remove stale/duplicate foreign .dotnet\\tools PATH entries in Windows Environment Variables; keep the canonical %USERPROFILE%\\.dotnet\\tools entry."
        + " Set DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0 for isolated .NET homes, then restart the host and start fresh agent sessions.";

    public static PathHealth Capture() => Read(target => Environment.GetEnvironmentVariable("PATH", target),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), OperatingSystem.IsWindows());

    internal static PathHealth Read(Func<EnvironmentVariableTarget, string?> read, string home, bool windows)
    {
        var process = read(EnvironmentVariableTarget.Process) ?? "";
        if (!windows) { return Inspect(process, null, null, home); }
        try
        {
            return Inspect(process, Environment.ExpandEnvironmentVariables(read(EnvironmentVariableTarget.Machine) ?? ""),
                Environment.ExpandEnvironmentVariables(read(EnvironmentVariableTarget.User) ?? ""), home);
        }
        catch (Exception e) when (e is SecurityException or UnauthorizedAccessException or IOException)
        {
            return Inspect(process, null, null, home) with { ReadFailed = true };
        }
    }

    internal static PathHealth Inspect(string process, string? machine, string? user, string home)
    {
        var registry = machine is null || user is null ? null : string.Join(';', new[] { machine, user }.Where(p => p.Length > 0));
        var canonical = Normalize(home) + @"\.dotnet\tools";
        int Foreign(string value) => value.Split(';').Count(entry =>
        {
            var path = Normalize(entry);
            return path.EndsWith(@"\.dotnet\tools", StringComparison.OrdinalIgnoreCase)
                && !path.Equals(canonical, StringComparison.OrdinalIgnoreCase)
                && !path.Equals(@"%USERPROFILE%\.dotnet\tools", StringComparison.OrdinalIgnoreCase);
        });
        return new(process.Length, registry?.Length, Foreign(process) + (registry is null ? 0 : Foreign(registry)));
    }

    static string Normalize(string value) => value.Trim().Trim('"').Trim().Replace('/', '\\').TrimEnd('\\');
}
