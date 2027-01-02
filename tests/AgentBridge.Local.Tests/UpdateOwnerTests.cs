using AgentBridge.Local.Updates;
using Xunit;

namespace AgentBridge.Local.Tests;

public sealed class UpdateOwnerTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("update-owner-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Theory]
    [InlineData("{\"Owner\":\"supervisor\"}", true)]
    [InlineData(" {\n \"Owner\" : \"supervisor\" }\n", true)]
    // A later release may say more; who owns updates is still the one member.
    [InlineData("{\"Owner\":\"supervisor\",\"Since\":\"2026-12-18\"}", true)]
    [InlineData("{\"Owner\":\"app\"}", false)]
    [InlineData("{\"Owner\":\"super\\u0076isor\"}", true)]
    [InlineData("{\"Owner\":\"\\uD800\"}", false)]
    [InlineData("{\"Owner\":\"supervisor\\uD800\"}", false)]
    [InlineData("{\"Owner\":\"Supervisor\"}", false)]
    [InlineData("{\"Owner\":\"supervisor \"}", false)]
    [InlineData("{\"owner\":\"supervisor\"}", false)]
    [InlineData("{\"Owner\":true}", false)]
    [InlineData("{\"Owner\":[\"supervisor\"]}", false)]
    [InlineData("{\"Owner\":\"app\",\"Owner\":\"supervisor\"}", false)]
    [InlineData("{\"Owner\":\"supervisor\"", false)]
    [InlineData("\"supervisor\"", false)]
    [InlineData("supervisor", false)]
    [InlineData("", false)]
    public void Updates_are_the_supervisors_only_when_the_switch_file_says_exactly_that(string text, bool supervisor)
    {
        File.WriteAllText(Path.Combine(root, UpdateOwner.FileName), text);
        Assert.Equal(supervisor, UpdateOwner.Supervisor(root));
    }

    [Fact]
    public void A_link_swapped_in_between_the_look_and_the_open_means_todays_path()
    {
        // Only Windows opens the link itself; elsewhere the open follows it (#9396).
        if (!OperatingSystem.IsWindows()) { return; }
        var path = Path.Combine(root, UpdateOwner.FileName);
        File.WriteAllText(path, "{\"Owner\":\"app\"}");
        var outside = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "outside")).FullName, UpdateOwner.FileName);
        File.WriteAllText(outside, "{\"Owner\":\"supervisor\"}");
        try { File.CreateSymbolicLink(Path.Combine(root, "probe"), outside); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { return; }
        InstallStateFile.BeforeOpen.Value = p => { File.Delete(p); File.CreateSymbolicLink(p, outside); };
        try { Assert.False(UpdateOwner.Supervisor(root)); }
        finally { InstallStateFile.BeforeOpen.Value = null; }
    }

    [Fact]
    public void A_missing_or_oversized_switch_file_or_a_missing_root_means_todays_path()
    {
        Assert.False(UpdateOwner.Supervisor(root));
        Assert.False(UpdateOwner.Supervisor(Path.Combine(root, "gone")));
        File.WriteAllText(Path.Combine(root, UpdateOwner.FileName), "{\"Owner\":\"supervisor\",\"Pad\":\"" + new string('x', 4096) + "\"}");
        Assert.False(UpdateOwner.Supervisor(root));
        Directory.CreateDirectory(Path.Combine(root, "as-a-folder", UpdateOwner.FileName));
        Assert.False(UpdateOwner.Supervisor(Path.Combine(root, "as-a-folder")));
    }

    // #8403: a host asks from the folder it runs in, the old in-place folder or a slot; a build run anywhere else (Copilot on
    // #8507: a bin\Debug two levels down, say) is in no installation, so no switch file can turn its hand-over on.
    [Theory]
    [InlineData("current", true)]
    [InlineData("CURRENT/", true)]
    [InlineData("slots/0.1.2-abc", true)]
    [InlineData("slots/0.1.2-abc/", true)]
    [InlineData("bin/Debug", false)]
    [InlineData("tools/0.1.2", false)]
    [InlineData("slots", false)]
    [InlineData("slots/a/b", false)]
    public void A_payload_folder_is_in_the_installation_above_it_only_as_current_or_a_slot(string payload, bool installed) =>
        Assert.Equal(installed ? Path.GetFullPath(root) : null, UpdateOwner.RootOf(Path.Combine(root, payload)));
}
