using System.Text.Json;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal sealed class LaunchVerificationConfiguration(string folder, LaunchConfig running)
{
    string baseline = Text(running);

    // launch.workspaces is read live by the launcher, so only the rest of the section needs a restart to apply.
    static string Text(LaunchConfig launch) => JsonSerializer.Serialize(launch with { Workspaces = [] }, ProtocolJson.Options);

    internal string? Unavailable() => Check(Volatile.Read(ref baseline));

    internal void Applied(LaunchConfig configuration)
    {
        var applied = Text(configuration);
        if (Check(applied) is { } why) { throw new InvalidOperationException(why); }
        Volatile.Write(ref baseline, applied);
    }

    string? Check(string expected)
    {
        var (configured, problem) = HostSettings.Load(folder);
        if (problem is not null || configured.LaunchProblems.Count > 0)
        { return "Repair the profile's launch configuration and restart the host before verification."; }
        return configured.ReadOnly || Text(configured.Launch) != expected
            ? "Launch settings changed. Explicitly restart the host before verification." : null;
    }
}
