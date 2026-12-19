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
    public void A_missing_or_oversized_switch_file_or_a_missing_root_means_todays_path()
    {
        Assert.False(UpdateOwner.Supervisor(root));
        Assert.False(UpdateOwner.Supervisor(Path.Combine(root, "gone")));
        File.WriteAllText(Path.Combine(root, UpdateOwner.FileName), "{\"Owner\":\"supervisor\",\"Pad\":\"" + new string('x', 4096) + "\"}");
        Assert.False(UpdateOwner.Supervisor(root));
        Directory.CreateDirectory(Path.Combine(root, "as-a-folder", UpdateOwner.FileName));
        Assert.False(UpdateOwner.Supervisor(Path.Combine(root, "as-a-folder")));
    }

    // The host asks from the folder it runs in: the old in-place folder, or a version folder two levels down.
    [Theory]
    [InlineData("current")]
    [InlineData("CURRENT/")]
    [InlineData("slots/0.1.2-abc")]
    [InlineData("versions/0.1.2/")]
    public void The_installation_of_a_payload_folder_is_the_root_it_sits_under(string payload) =>
        Assert.Equal(Path.GetFullPath(root), UpdateOwner.RootOf(Path.Combine(root, payload)));

    // Copilot on #8507: any other two-level folder (a build's bin\Debug, tools\x) is in no installation.
    [Theory]
    [InlineData("bin/Debug")]
    [InlineData("tools/0.1.2")]
    [InlineData("slots")]
    [InlineData("slots/a/b")]
    public void A_folder_that_is_not_current_or_a_version_folder_is_in_no_installation(string payload) =>
        Assert.Null(UpdateOwner.RootOf(Path.Combine(root, payload)));

    [Fact]
    public void A_folder_with_nothing_above_it_is_in_no_installation() => Assert.Null(UpdateOwner.RootOf(Path.GetPathRoot(root)!));
}
