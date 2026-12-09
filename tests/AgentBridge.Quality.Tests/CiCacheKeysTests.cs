using System.Text;
using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public sealed class CiCacheKeysTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "cache-keys-" + Guid.NewGuid().ToString("N"));
    const string Project = "src/A/A.csproj";

    public CiCacheKeysTests()
    {
        Write(Project, "<Project><ItemGroup><ProjectReference Include=\"../B/B.csproj\" /></ItemGroup></Project>");
        Write("src/B/B.csproj", "<Project><ItemGroup><ProjectReference Include=\"../C/C.csproj\" /></ItemGroup></Project>");
        Write("src/C/C.csproj", "<Project />");
        Write("src/A/A.cs", "class A {}\n");
        Write("src/B/B.cs", "class B {}\n");
        Write("src/C/C.cs", "class C {}\n");
        Write("global.json", "{\"sdk\":{\"version\":\"10.0.404\"}}\n");
    }

    [Fact]
    public void Checkout_location_creation_order_timestamps_and_excluded_outputs_do_not_change_keys()
    {
        var before = Keys();
        using var other = new CiCacheKeysTests();
        foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories).Reverse())
        {
            other.Write(Path.GetRelativePath(root, file), File.ReadAllText(file));
            File.SetLastWriteTimeUtc(file, DateTime.UnixEpoch);
        }
        Assert.Equal(before, other.Keys());
        Assert.Equal(before, Keys());
        Write("src/A/obj/generated.cs", "ignored");
        Write("src/A/bin/A.dll", "ignored");
        Write(".git/index", "ignored");
        Assert.Equal(before, Keys());
    }

    [Theory]
    [InlineData("packages.lock.json", "{}")]
    [InlineData("src/B/packages.lock.json", "{}")]
    [InlineData("Directory.Packages.props", "<Project />")]
    [InlineData("Directory.Build.props", "<Project />")]
    [InlineData("Directory.Build.targets", "<Project />")]
    [InlineData("nuget.config", "<configuration />")]
    [InlineData("NuGet.Config", "<configuration />")]
    [InlineData("NUGET.CONFIG", "<configuration />")]
    [InlineData(".config/dotnet-tools.json", "{}")]
    [InlineData("global.json", "{}")]
    [InlineData("Packages.Lock.json", "{}", false)]
    [InlineData("Global.json", "{}", false)]
    [InlineData(".CONFIG/DOTNET-TOOLS.JSON", "{}", false)]
    [InlineData("src/C/C.csproj", "<Project><ItemGroup><PackageReference Include=\"X\" Version=\"2\" /></ItemGroup></Project>")]
    public void Every_restore_input_invalidates_both_keys(string path, string content, bool canonicalCase = true)
    {
        if (!canonicalCase) { File.Delete(Path.Combine(root, "global.json")); Write(path, content); }
        var before = Keys();
        Write(path, content + "\n");
        var after = Keys();
        Assert.Equal(canonicalCase || OperatingSystem.IsWindows(), before.NuGet != after.NuGet);
        Assert.Equal(canonicalCase || OperatingSystem.IsWindows(), before.Build != after.Build);
    }

    [Theory]
    [InlineData("src/A/A.cs")]
    [InlineData("src/B/B.cs")]
    [InlineData("src/C/C.cs")]
    [InlineData("src/A/new.json")]
    public void Source_and_transitive_reference_inputs_invalidate_only_build_output(string path)
    {
        var before = Keys();
        Write(path, "changed\n");
        var after = Keys();
        Assert.Equal(before.NuGet, after.NuGet);
        Assert.NotEqual(before.Build, after.Build);
    }

    [Fact]
    public void Deletion_rename_linked_source_binary_bytes_and_sdk_changes_invalidate_build_output()
    {
        var before = Keys();
        File.Delete(Path.Combine(root, "src", "C", "C.cs"));
        Assert.NotEqual(before.Build, Keys().Build);
        before = Keys();
        File.Move(Path.Combine(root, "src", "B", "B.cs"), Path.Combine(root, "src", "B", "Renamed.cs"));
        Assert.NotEqual(before.Build, Keys().Build);
        Write(Project, "<Project><ItemGroup><Compile Include=\"" + (OperatingSystem.IsWindows() ? "../../SHARED/linked.CS" : "../../shared/Linked.cs") + "\" /></ItemGroup></Project>");
        Write("shared/Linked.cs", "class Linked {}");
        before = Keys();
        Write("shared/Linked.cs", "class Changed {}");
        Assert.NotEqual(before.Build, Keys().Build);
        var binary = Path.Combine(root, "src", "A", "data.bin");
        File.WriteAllBytes(binary, [0, 13, 10, 255]);
        before = Keys();
        File.WriteAllBytes(binary, [0, 10, 255]);
        Assert.NotEqual(before.Build, Keys().Build);
        Assert.NotEqual(Keys().Build, Keys("10.0.405").Build);
    }

    [Fact]
    public void Unrelated_project_source_is_not_part_of_the_reference_closure()
    {
        Write("src/Other/Other.csproj", "<Project />");
        var before = Keys();
        Write("src/Other/Other.cs", "class Unrelated {}");
        Assert.Equal(before, Keys());
    }

    [Fact]
    public void Literal_paths_resolve_to_inventory_spelling_using_platform_casing()
    {
        var project = OperatingSystem.IsWindows() ? "SRC/a/a.CSPROJ" : Project;
        Assert.Equal(Keys(), Keys(project: project));
        Write(Project, $"<Project><ItemGroup><ProjectReference Include=\"{(OperatingSystem.IsWindows() ? "../b/b.CSPROJ" : "../B/B.csproj")}\" /></ItemGroup></Project>");
        var before = Keys();
        Write("src/B/B.cs", "class Changed {}");
        Assert.NotEqual(before.Build, Keys().Build);
    }

    [Theory]
    [InlineData("Directory.Build.props", true)]
    [InlineData("Directory.Build.targets", true)]
    [InlineData("Directory.Packages.props", true)]
    [InlineData("Directory.Build.PROPS", false)]
    [InlineData("Directory.Build.TARGETS", false)]
    [InlineData("Directory.Packages.PROPS", false)]
    public void Shared_build_files_include_linked_globs_and_references_with_platform_casing(string name, bool canonicalCase)
    {
        Write(name, "<Project><ItemGroup Condition=\"'$(MSBuildProjectName)' == 'A'\"><ProjectReference Include=\"../C/C.csproj\" /><Compile Include=\"../../shared/*.cs\" /></ItemGroup></Project>");
        Write(Project, "<Project />");
        Write("shared/One.cs", "class One {}");
        var included = canonicalCase || OperatingSystem.IsWindows();
        var before = Keys();
        Write("shared/Two.cs", "class Two {}");
        Assert.Equal(included, before.Build != Keys().Build);
        before = Keys();
        Write("src/C/C.cs", "class Changed {}");
        Assert.Equal(included, before.Build != Keys().Build);
    }

    [Theory]
    [InlineData("Compile", "../../shared/*.cs; ../../common/*.cs", "common/Two.cs")]
    [InlineData("compile", "; ../../shared/*.cs; ; ../../common/*.cs; ", "common/Two.cs")]
    [InlineData("projectreference", "; ../B/B.csproj; ; ../C/C.csproj; ", "src/C/C.cs")]
    public void Item_path_lists_trim_whitespace_and_ignore_empty_entries(string item, string paths, string changed)
    {
        Write(Project, $"<Project><ItemGroup><{item} Include=\"{paths}\" /></ItemGroup></Project>");
        Write("src/B/B.csproj", "<Project />");
        Write("shared/One.cs", "class One {}");
        Write("common/Two.cs", "class Two {}");
        var before = Keys();
        Write(changed, "class Changed {}");
        Assert.NotEqual(before.Build, Keys().Build);
    }

    [Theory]
    [InlineData("data.bin")]
    [InlineData("data.unknown")]
    [InlineData("Raw.cs")]
    [InlineData("Raw.razor")]
    [InlineData("Raw.cshtml")]
    [InlineData("Raw.resx")]
    [InlineData("Raw.xaml")]
    public void Binary_and_raw_string_source_newlines_are_hashed_verbatim(string name)
    {
        const string source = "class Raw { const string Value = \"\"\"\r\nfirst\r\nsecond\r\n\"\"\"; }\r\n";
        Write("src/A/" + name, source);
        var before = Keys();
        Write("src/A/" + name, source.Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.NotEqual(before.Build, Keys().Build);
    }

    [Theory]
    [InlineData("<PropertyGroup><applicationmanifest>\n  ../../shared/app.manifest\n</applicationmanifest><ApplicationIcon /></PropertyGroup>")]
    [InlineData("<ItemGroup><Reference Include=\"Shared\" hintpath=\"../../shared/app.manifest\" /></ItemGroup>")]
    public void External_file_properties_and_attribute_metadata_are_inputs_too(string input)
    {
        Write(Project, "<Project>" + input + "</Project>");
        Write("shared/app.manifest", "<assembly />");
        var before = Keys();
        Write("shared/app.manifest", "<assembly manifestVersion=\"1.0\" />");
        Assert.NotEqual(before.Build, Keys().Build);
    }

    [Theory]
    [InlineData("<Project><ItemGroup><ProjectReference Include=\"../missing.csproj\" /></ItemGroup></Project>")]
    [InlineData("<Project><ItemGroup><ProjectReference Include=\"$(Other)\" /></ItemGroup></Project>")]
    [InlineData("<Project><ItemGroup><Compile Include=\"../../../../outside.cs\" /></ItemGroup></Project>")]
    [InlineData("<Project><Import Project=\"extra.targets\" /></Project>")]
    [InlineData("<broken")]
    public void Unprovable_inputs_return_an_error_without_a_cache_key(string project)
    {
        Write(Project, project);
        using var output = new StringWriter();
        Assert.Equal(2, Program.Run(["ci-cache-keys", "--repo", root, "--project", Project, "--sdk-version", "10.0.404"], output));
        Assert.StartsWith("ci-cache-keys: error:", output.ToString());
        Assert.DoesNotContain("nuget-v1-", output.ToString());
    }

    (string NuGet, string Build) Keys(string sdk = "10.0.404", string project = Project)
    {
        using var output = new StringWriter();
        var code = Program.Run(["ci-cache-keys", "--repo", root, "--project", project, "--sdk-version", sdk], output);
        Assert.True(code == 0, output.ToString());
        using var json = JsonDocument.Parse(output.ToString());
        return (json.RootElement.GetProperty("nugetKey").GetString()!, json.RootElement.GetProperty("buildKey").GetString()!);
    }

    void Write(string path, string content)
    {
        var full = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, new UTF8Encoding(false));
    }

    public void Dispose() => Directory.Delete(root, true);
}
