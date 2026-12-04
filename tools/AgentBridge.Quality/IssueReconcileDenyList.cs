namespace AgentBridge.Quality;

static class IssueReconcileDenyList
{
    internal static bool Contains(string repo, int number) =>
        repo.Equals("danswett/agent-bridge", StringComparison.OrdinalIgnoreCase) && number is 4859 or 747;
}
