namespace AgentBridge.Quality;

static class CiGateJobs
{
    internal static HashSet<string> Echoes(IEnumerable<string> failedJobs, StringComparer comparer)
    {
        var gates = new HashSet<string>(comparer);
        foreach (var name in failedJobs.Select(name => name.Split(" (")[0]))
        {
            if (new[] { "plan", "runner-pool", "product", "product-complete", "ha-integration", "light-node", "light-dotnet", "light-pwa" }.Contains(name, comparer))
                gates.Add("quality-gate");
            if (new[] { "plan", "app-pack", "app", "app-installer" }.Contains(name, comparer))
                gates.Add("app-gate");
        }
        return gates;
    }
}
