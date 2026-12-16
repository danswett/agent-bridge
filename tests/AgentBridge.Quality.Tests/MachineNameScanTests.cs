using System.Text.RegularExpressions;

namespace AgentBridge.Quality.Tests;

// Owner principle on #2643: no machine name or list anywhere in code, scripts, docs or tests, so
// fleet membership can only come from the relay roster. Fixtures are exempt.
public class MachineNameScanTests
{
    // The shapes the fleet's machine names take (a numbered VM, also inside an underscore slug,
    // or the owner's name as a prefix), shared with the plan's machine-name-scan.
    static readonly Regex MachineName = MachineNameScan.RepoNames;

    // Areas a later #2643 slice still has to clean (MachineNameScan.NotYetCleaned). The list only shrinks: an entry
    // with nothing left in it fails until it is removed. docs/design/ also names a machine the shapes above
    // can't catch, so it is cleaned with design/.
    static readonly string[] NotYetCleaned = MachineNameScan.NotYetCleaned;

    [Fact]
    public void Repo_scan_finds_no_machine_names_outside_fixtures()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var named = ChangedFiles.Tracked(root)
            .Where(path => !path.Split('/').Any(part => part.Equals("fixtures", StringComparison.OrdinalIgnoreCase)))
            .Where(path => File.Exists(Path.Combine(root, path)) && File.ReadAllText(Path.Combine(root, path)) is var text
                && !text.Contains('\0') && MachineName.IsMatch(text))
            .ToList();
        Assert.DoesNotContain(named, path => !NotYetCleaned.Any(area => path.StartsWith(area, StringComparison.Ordinal)));
        Assert.DoesNotContain(NotYetCleaned, area => !named.Any(path => path.StartsWith(area, StringComparison.Ordinal)));
    }
}
