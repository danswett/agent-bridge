namespace AgentBridge.Quality;

static class CiGateJobs
{
    internal static HashSet<string> Echoes(IEnumerable<string> failedJobs, StringComparer comparer)
    {
        var gates = new HashSet<string>(comparer) { "quality-gate" };
        // A standalone app-gate failure is not evidence of a test flake or a post-merge-only failure.
        if (failedJobs.Any(name => new[] { "app", "app-installer" }.Contains(name.Split(" (")[0], comparer)))
            gates.Add("app-gate");
        return gates;
    }
}
