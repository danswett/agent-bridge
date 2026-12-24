using System.Text.RegularExpressions;
using AgentBridge.Host.Core.Launch;

namespace AgentBridge.Host;

internal sealed partial class ReviewClaimSweeper(Func<IReadOnlyList<LaunchRequestRecord>> launches, Func<string, bool> placedElsewhere,
    Func<IReadOnlyCollection<string>> live, Func<(TimeSpan Timeout, string? VerdictFolder)> settings, TimeProvider time, Action<string> log)
{
    public const int DefaultMinutes = 45;

    internal sealed record Claim(string Key, string Repository, int Pr, string Head, string Family);

    internal static Claim? Parse(string? key) => null;

    public IReadOnlyList<Claim> Sweep() => launches is null || placedElsewhere is null || live is null || settings is null || time is null || log is null ? [] : [];
}