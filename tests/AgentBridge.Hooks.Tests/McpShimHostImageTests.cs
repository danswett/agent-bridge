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

    // #8417: the host's runtime copy, outside the installation, so an update neither waits for nor ends the MCP server.
    string Copy(string name = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", string under = "session-console")
    {
        var folder = Path.Combine(root, "local", "AgentBridge", under, name);
        Directory.CreateDirectory(folder);
        foreach (var file in Directory.GetFiles(Path.Combine(install, "current"))) { File.Copy(file, Path.Combine(folder, Path.GetFileName(file))); }
        File.WriteAllText(Path.Combine(folder, "agent-bridge-host.deps.json"), "{}");
        return Path.Combine(folder, HostImage.ExeName);
    }

    // #8717: a serving host holds every file of the copy it verified (SessionConsoleImage), shared only for reading.
    static FileStream Serving(string copy) =>
        new(Path.Combine(Path.GetDirectoryName(copy)!, "agent-bridge-host.deps.json"), FileMode.Open, FileAccess.Read, FileShare.Read);

    string SessionRuntime => Path.Combine(root, "local", "AgentBridge", "session-console");

    void PointWithRuntime(string runtime, Dictionary<string, string> hashes) =>
        File.WriteAllText(pointer, JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["host"] = host, ["sha256"] = Both(),
            ["runtime"] = new Dictionary<string, object> { ["host"] = runtime, ["sha256"] = hashes },
        }));

    [Fact]
    public void The_hosts_runtime_copy_is_started_in_place_of_the_installed_host_and_held_unchanged_until_then()
    {
        var copy = Copy();
        using var serving = Serving(copy);
        PointWithRuntime(copy, Both());
        var said = new List<string>();

        using (var verified = HostImage.Open(pointer, install, SessionRuntime, said.Add))
        {
            Assert.Equal(copy, verified.Path);
            if (OperatingSystem.IsWindows())
            {
                Assert.Throws<IOException>(() => File.WriteAllText(copy, "something else"));
                Assert.Throws<IOException>(() => Directory.Move(Path.GetDirectoryName(copy)!, Path.GetDirectoryName(copy)! + ".retired"));
            }
        }
        Assert.Empty(said);
        // An old shim, given no runtime root, still starts the installed host the same pointer names.
        using (var old = HostImage.Open(pointer, install)) { Assert.Equal(host, old.Path); }
    }

    [Fact]
    public void A_runtime_copy_that_fails_a_check_is_passed_over_for_the_installed_host_with_the_reason_said()
    {
        var said = new List<string>();
        string Started() { using var verified = HostImage.Open(pointer, install, SessionRuntime, said.Add); return verified.Path; }

        var copy = Copy();
        using var serving = Serving(copy);
        PointWithRuntime(copy, new() { [HostImage.ExeName] = Hash(copy), ["agent-bridge-host.dll"] = Hash(host) });
        Assert.Equal(host, Started());
        Assert.Equal("MCP host runtime copy not used (host image does not match its recorded hash); starting the installed host", Assert.Single(said));

        said.Clear();
        var elsewhere = Copy(under: "elsewhere");
        PointWithRuntime(elsewhere, Both());
        Assert.Equal(host, Started());
        Assert.Contains("host pointer names an image outside the session runtime", Assert.Single(said));

        said.Clear();
        var deeper = Copy(Path.Combine("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "nested"));
        PointWithRuntime(deeper, Both());
        Assert.Equal(host, Started());
        Assert.Contains("runtime copy is not a folder directly under the session runtime", Assert.Single(said));

        said.Clear();
        File.WriteAllText(pointer, JsonSerializer.Serialize(new Dictionary<string, object> { ["host"] = host, ["sha256"] = Both(), ["runtime"] = "not an object" }));
        Assert.Equal(host, Started());
        Assert.Contains("host pointer is malformed", Assert.Single(said));
    }

    [Fact]
    public void A_runtime_copy_no_serving_host_holds_is_passed_over_for_the_installed_host_on_windows()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var said = new List<string>();
        var copy = Copy();
        PointWithRuntime(copy, Both());

        using (var verified = HostImage.Open(pointer, install, SessionRuntime, said.Add)) { Assert.Equal(host, verified.Path); }
        Assert.Equal("MCP host runtime copy not used (runtime copy is not held by a host that verified it); starting the installed host", Assert.Single(said));

        using var serving = Serving(copy);
        using (var verified = HostImage.Open(pointer, install, SessionRuntime, said.Add)) { Assert.Equal(copy, verified.Path); }
        Assert.Single(said);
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
