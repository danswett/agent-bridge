using System.IO.Compression;
using System.Text.Json;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

public sealed class SessionBundleCollisionTests : IDisposable
{
    const string OldId = "0f3c4d5e-6a7b-4c8d-9e0f-a1b2c3d4e5f6";
    const string NewId = "11111111-2222-4333-8444-555555555555";
    static readonly DateTimeOffset Now = new(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);
    readonly Fixture fixture = new();

    public void Dispose() => fixture.Dispose();

    [Theory]
    [InlineData(AgentKind.Claude)]
    [InlineData(AgentKind.Codex)]
    public void A_destination_collision_preserves_the_existing_session_and_removes_only_staging(AgentKind kind)
    {
        var homes = new AgentHomes(fixture.CopilotHome, fixture.ClaudeHome, fixture.CodexHome);
        var cwd = Directory.CreateDirectory(Path.Combine(fixture.Root, "repo")).FullName;
        var zip = Bundle(kind, "original");
        var unpack = Path.Combine(fixture.Root, "unpack");
        var installed = SessionBundles.Install(zip, kind, OldId, NewId, cwd, homes, unpack, 4096, Now);
        var before = File.ReadAllBytes(installed);
        Assert.True(SessionBundles.Exists(kind, homes, NewId));
        Assert.Contains(NewId, File.ReadAllText(installed));
        Assert.DoesNotContain(OldId, File.ReadAllText(installed));
        using (var transcript = JsonDocument.Parse(File.ReadAllText(installed)))
        {
            var holder = kind == AgentKind.Claude ? transcript.RootElement : transcript.RootElement.GetProperty("payload");
            Assert.Equal(cwd, holder.GetProperty("cwd").GetString());
        }

        var collision = Bundle(kind, "replacement");
        var bundleBefore = File.ReadAllBytes(collision);
        Assert.Throws<IOException>(() => SessionBundles.Install(collision, kind, OldId, NewId, cwd, homes, unpack, 4096, Now));

        Assert.True(File.Exists(installed));
        Assert.Equal(before, File.ReadAllBytes(installed));
        Assert.True(SessionBundles.Exists(kind, homes, NewId));
        Assert.False(Directory.Exists(unpack));
        Assert.Equal(bundleBefore, File.ReadAllBytes(collision));
        Assert.Throws<IOException>(() => SessionBundles.Install(collision, kind, OldId, NewId, cwd, homes, unpack, 4096, Now));
        Assert.Equal(before, File.ReadAllBytes(installed));
        Assert.False(Directory.Exists(unpack));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(installed)!, "*.tmp"));
    }

    [Fact]
    public void A_move_that_fails_after_copying_partial_bytes_removes_only_its_reserved_file()
    {
        var source = Path.Combine(fixture.Root, "source.jsonl");
        var destination = Path.Combine(fixture.Root, "destination.jsonl");
        File.WriteAllText(source, "original transcript");
        var failure = new IOException("synthetic cross-volume move failure");

        var error = Assert.Throws<IOException>(() => SessionBundles.MoveTranscript(source, destination, (from, staging, overwrite) =>
        {
            Assert.Equal(source, from);
            Assert.True(overwrite);
            Assert.True(File.Exists(staging));
            Assert.NotEqual(destination, staging);
            File.WriteAllText(staging, "partial copy");
            throw failure;
        }));

        Assert.Same(failure, error);
        Assert.Equal("original transcript", File.ReadAllText(source));
        Assert.False(File.Exists(destination));
        Assert.Equal([source], Directory.GetFiles(fixture.Root));
    }

    string Bundle(AgentKind kind, string content)
    {
        var zip = Path.Combine(fixture.Root, content + ".zip");
        using var archive = ZipFile.Open(zip, ZipArchiveMode.Create);
        using var writer = new StreamWriter(archive.CreateEntry(OldId + ".jsonl").Open());
        writer.Write(kind == AgentKind.Claude
            ? JsonSerializer.Serialize(new { type = "user", sessionId = OldId, cwd = "old-folder", message = new { role = "user", content } })
            : JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = OldId, cwd = "old-folder", content } }));
        return zip;
    }
}
