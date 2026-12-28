namespace AgentBridge.Quality.Tests;

// The backstop for the native app-brand repository guard (tools/AgentBridge.Quality/RepoGuards/AppBrand.cs, #537): ci.yml's plan
// job runs it as `repo-guards`; this fact was App.Tests' AppBrandTests one until it moved (that class keeps the others).
public class AppBrandTests
{
    [Fact]
    public void No_windows_app_or_host_copy_types_the_product_name_by_hand() =>
        Assert.Empty(AppBrand.Run(ChangedFiles.RepoRoot(AppContext.BaseDirectory)).Select(v => v.Text));

    [Fact]
    public void A_hand_typed_name_is_its_file_line_and_code_and_comments_fonts_design_and_the_task_folder_are_not()
    {
        var root = Path.Combine(Path.GetTempPath(), $"brand-{Guid.NewGuid():N}");
        foreach (var (path, text) in new[] { ("src/AgentBridge.Host/A.cs", "// \"Slipgates\"\n  var t = \"Agent Bridge host\";\nvar f = \"Slipgates Sans\";"),
            ("src/AgentBridge.App/Design/Gen.xaml", "\"Slipgates\""), ("src/AgentBridge.App/obj/G.cs", "\"Slipgates\""),
            ("src/AgentBridge.Local/ScriptTaskPlan.cs", "    public const string Folder = @\"\\Slipgates\\\";"), ("src/AgentBridge.App.Core/B.xaml", "<!-- \"Bridge Host\" -->") })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, path))!);
            File.WriteAllText(Path.Combine(root, path), text);
        }
        foreach (var project in new[] { "AgentBridge.Host.Core", "AgentBridge.Host.Delivery", "AgentBridge.HostLauncher" }) { Directory.CreateDirectory(Path.Combine(root, "src", project)); }
        try
        {
            var path = Path.Combine("src", "AgentBridge.Host", "A.cs");
            Assert.Equal<RepoGuardViolation>([new($"{path}:2: var t = \"Agent Bridge host\";", "src/AgentBridge.Host/A.cs", 2)], AppBrand.Run(root));
        }
        finally { Directory.Delete(root, true); }
    }
}
