using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

sealed class SizeBand
{
    public long Soft { get; set; }
    public long Hard { get; set; }
}

sealed class SizeException
{
    public int Pr { get; set; }
    public string Head { get; set; } = "";
    public string Reason { get; set; } = "";
}

sealed class SizeCapConfig
{
    public SizeBand Sensitive { get; set; } = new();
    public SizeBand NonSensitive { get; set; } = new();
    public List<SizeException> Exceptions { get; set; } = [];

    public void Validate()
    {
        if (new[] { Sensitive, NonSensitive }.Any(b => b is null || b.Soft <= 0 || b.Hard < b.Soft)
            || Exceptions is null || Exceptions.Any(e => e is null || e.Pr <= 0
                || !Regex.IsMatch(e.Head ?? "", @"\A[0-9a-fA-F]{40}\z") || string.IsNullOrWhiteSpace(e.Reason)))
            throw new FormatException("size_cap needs positive soft <= hard bands and exceptions with PR, full head SHA and written reason.");
    }

    public (string? Failure, string? Note) Evaluate(PullRequestFacts pr, bool sensitive)
    {
        var band = sensitive ? Sensitive : NonSensitive;
        var classification = sensitive ? "sensitive" : "non-sensitive";
        var numbers = $"class={classification} soft={band.Soft} hard={band.Hard} head={pr.HeadSha}";
        if (!pr.FilesComplete || pr.Whole is null or < 0)
            return ($"size WHOLE=unknown {numbers}: incomplete own-delta counts", null);
        var whole = pr.Whole.Value;
        if (whole <= band.Soft)
            return (null, null);
        var exception = Exceptions.FirstOrDefault(e => e.Pr == pr.Number
            && string.Equals(e.Head, pr.HeadSha, StringComparison.OrdinalIgnoreCase));
        var detail = $"size WHOLE={whole}{(pr.StackLayer ? $" measured as a stack layer on {pr.BaseRef}...head" : "")} {numbers}";
        if (whole > band.Hard && exception is null)
            return (detail, null);
        return (null, $"{detail}: over soft by {whole - band.Soft}"
            + (whole > band.Hard ? $"; written exception: {exception!.Reason}" : ""));
    }
}
