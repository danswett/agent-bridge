namespace AgentBridge.Quality;

/// <summary>
/// outcome_guard (owner Q1, Dec 6, #4791): a pull request that changes a delivery file either changes a typed-delivery
/// contract test too or says in its description that it changes no delivery outcome.
/// </summary>
sealed class OutcomeGuardConfig
{
    public List<string> Paths { get; set; } = [];
    public List<string> Tests { get; set; } = [];
    public string Statement { get; set; } = "";

    public void Validate()
    {
        if (Paths is null || Paths.Count == 0 || Paths.Any(string.IsNullOrWhiteSpace)
            || Tests is null || Tests.Count == 0 || Tests.Any(string.IsNullOrWhiteSpace) || string.IsNullOrWhiteSpace(Statement))
            throw new FormatException("outcome_guard needs paths, tests and a statement.");
    }

    /// <summary>The failure, or null. An incomplete file list fails closed: it could hide a guarded file.</summary>
    public string? Evaluate(PullRequestFacts pr)
    {
        var paths = Paths.Select(p => new Glob(p, ignoreCase: true)).ToList();
        var tests = Tests.Select(p => new Glob(p, ignoreCase: true)).ToList();
        var guarded = pr.Files.Where(f => paths.Any(g => g.IsMatch(f))).ToList();
        if (guarded.Count == 0 && pr.FilesComplete)
            return null;
        if (pr.Body.Contains(Statement, StringComparison.OrdinalIgnoreCase))
            return null;
        if (pr.FilesComplete && pr.Files.Any(f => tests.Any(g => g.IsMatch(f))))
            return null;
        var what = guarded.Count > 0 ? $"it touches {MergeRule.Printable(guarded[0])}{(guarded.Count > 1 ? $" (+{guarded.Count - 1} more)" : "")}" : "its file list is incomplete";
        return $"{what} with no typed-delivery test change: change one or state '{Statement}' in the description";
    }
}
