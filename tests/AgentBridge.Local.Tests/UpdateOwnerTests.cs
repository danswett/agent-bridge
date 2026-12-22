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
}
