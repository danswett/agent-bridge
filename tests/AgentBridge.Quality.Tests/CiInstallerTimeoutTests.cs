using System.Globalization;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public sealed class CiInstallerTimeoutTests
{
    [Theory]
    [InlineData("win-x64")]
    [InlineData("win-arm64")]
    public void Installer_legs_have_enforced_sub_thirty_minute_job_budgets(string runtime)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(
            ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"))));
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode).Children["jobs"];
        var installer = (YamlMappingNode)jobs.Children["app-installer"];
        Assert.True(installer.Children.TryGetValue("timeout-minutes", out var timeout),
            "Installer hangs must be bounded by a job timeout, not GitHub's six-hour default.");
        Assert.Equal("${{ matrix.timeout }}", timeout.ToString());
        var matrix = (YamlMappingNode)((YamlMappingNode)installer.Children["strategy"]).Children["matrix"];
        var legs = ((YamlSequenceNode)matrix.Children["include"]).Children.Cast<YamlMappingNode>();
        var leg = Assert.Single(legs, item => item.Children["runtime"].ToString() == runtime);
        Assert.True(leg.Children.TryGetValue("timeout", out var budget));
        Assert.True(int.TryParse(budget.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes));
        Assert.InRange(minutes, 1, 29);
        Assert.False(installer.Children.TryGetValue("continue-on-error", out var ignored) && ignored.ToString() != "false",
            "A timed-out installer must remain a failed job.");
    }
}
