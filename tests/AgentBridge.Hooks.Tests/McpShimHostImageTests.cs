using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.McpShim;
using Xunit;

// The MCP shim starts only the installed host its pointer names and hashes (#7455).
public sealed class McpShimHostImageTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("mcp-shim-").FullName;
    readonly string install;
    readonly string host;
    readonly string pointer;

    public McpShimHostImageTests()
    {
        install = Path.Combine(root, "AgentBridge");
        host = Path.Combine(install, "current", HostImage.ExeName);
        pointer = Path.Combine(root, "runtime", "mcp", "host.json");
        Directory.CreateDirectory(Path.GetDirectoryName(host)!);
        Directory.CreateDirectory(Path.GetDirectoryName(pointer)!);
        File.WriteAllText(host, "the host");
        File.WriteAllText(Path.Combine(install, "current", "agent-bridge-host.dll"), "its code");
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    static string Hash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));

    void Point(string image, Dictionary<string, string> hashes) =>
        File.WriteAllText(pointer, JsonSerializer.Serialize(new Dictionary<string, object> { ["host"] = image, ["sha256"] = hashes }));

    Dictionary<string, string> Both() => new()
    {
        [HostImage.ExeName] = Hash(host),
        ["agent-bridge-host.dll"] = Hash(Path.Combine(install, "current", "agent-bridge-host.dll")),
    };

    [Fact]
    public void The_named_host_with_its_recorded_hashes_is_started_and_held_unchanged_until_then()
    {
        Point(host, Both());

        using (var verified = HostImage.Open(pointer, install))
        {
            Assert.Equal(host, verified.Path);
            if (OperatingSystem.IsWindows())
            {
                Assert.Throws<IOException>(() => File.WriteAllText(host, "something else"));
                Assert.Throws<IOException>(() => File.Delete(Path.Combine(install, "current", "agent-bridge-host.dll")));
            }
        }
        File.WriteAllText(host, "released");
    }

    [Fact]
    public void A_host_that_differs_from_its_recorded_hash_is_not_started()
    {
        var hashes = Both();
        Point(host, hashes);
        File.WriteAllText(Path.Combine(install, "current", "agent-bridge-host.dll"), "other code");

        Assert.Equal("host image does not match its recorded hash", Assert.Throws<HostImageException>(() => HostImage.Open(pointer, install)).Message);
    }

    [Fact]
    public void Only_the_host_inside_the_registered_installation_is_started()
    {
        var elsewhere = Path.Combine(root, "elsewhere", HostImage.ExeName);
        Directory.CreateDirectory(Path.GetDirectoryName(elsewhere)!);
        File.Copy(host, elsewhere);
        Point(elsewhere, new() { [HostImage.ExeName] = Hash(elsewhere) });
        Assert.Equal("host pointer names an image outside the installation", Assert.Throws<HostImageException>(() => HostImage.Open(pointer, install)).Message);

        Point(Path.Combine(install, "current", "..", "..", "elsewhere", HostImage.ExeName), new() { [HostImage.ExeName] = Hash(elsewhere) });
        Assert.Equal("host pointer names an image outside the installation", Assert.Throws<HostImageException>(() => HostImage.Open(pointer, install)).Message);

        var other = Path.Combine(install, "current", "other.exe");
        File.Copy(host, other);
        Point(other, new() { ["other.exe"] = Hash(other) });
        Assert.Equal("host pointer names something other than the host", Assert.Throws<HostImageException>(() => HostImage.Open(pointer, install)).Message);
    }

    [Fact]
    public void A_pointer_that_is_missing_malformed_or_does_not_hash_the_host_starts_nothing()
    {
        Assert.Equal("no host pointer yet", Assert.Throws<HostImageException>(() => HostImage.Open(pointer, install)).Message);

        Point(host, new() { ["agent-bridge-host.dll"] = Hash(Path.Combine(install, "current", "agent-bridge-host.dll")) });
        Assert.Equal("host pointer records no hash for the host", Assert.Throws<HostImageException>(() => HostImage.Open(pointer, install)).Message);

        Point(host, new() { [HostImage.ExeName] = "abc" });
        Assert.Equal("host pointer is malformed", Assert.Throws<HostImageException>(() => HostImage.Open(pointer, install)).Message);

        Point(host, new() { [HostImage.ExeName] = Hash(host), [@"..\agent-bridge-host.dll"] = Hash(host) });
        Assert.Equal("host pointer is malformed", Assert.Throws<HostImageException>(() => HostImage.Open(pointer, install)).Message);

        File.WriteAllText(pointer, new string(' ', 5000));
        Assert.Equal("host pointer is empty or too large", Assert.Throws<HostImageException>(() => HostImage.Open(pointer, install)).Message);
    }
}
