using System.Runtime.InteropServices;
using AgentBridge.App.Core;
using Xunit;

public sealed class O158ProbeTests
{
    [Theory]
    [InlineData(@"\\?\")]
    [InlineData(@"\\.\")]
    public void A_Windows_install_alias_cannot_receive_the_staged_helper(string prefix) => CheckAlias(prefix);

    [ShortAliasFact]
    public void A_genuine_short_install_alias_cannot_receive_the_staged_helper() => CheckAlias("short");

    void CheckAlias(string prefix)
    {
        if (!OperatingSystem.IsWindows()) return;
        var home = Path.Combine(Path.GetTempPath(), "ab-o158-" + Guid.NewGuid().ToString("N"));
        try
        {
            var root = Path.Combine(home, "install");
            var packages = Path.Combine(root, "packages");
            var helper = Path.Combine(root, "current", "agent-bridge-hostw.exe");
            Directory.CreateDirectory(packages);
            Directory.CreateDirectory(Path.GetDirectoryName(helper)!);
            File.WriteAllBytes(helper, HostwBundleTests.Bundle());
            var package = Path.Combine(packages, "older.nupkg");
            File.WriteAllText(package, "older target");
            var request = new UpdateCoordinatorRequest(root, packages, package,
                HostwBundleTests.Digest(File.ReadAllBytes(package)), "AgentBridgeApp", "0.1.1", [], 11, 123);
            var alias = prefix + root + @"\handoff";
            if (prefix == "short")
            {
                var shortRoot = ShortPath(root);
                Assert.NotEqual(root.ToUpperInvariant(), shortRoot.ToUpperInvariant());
                alias = shortRoot + @"\handoff";
            }
            var error = Assert.Throws<InvalidDataException>(() =>
            {
                using var copy = new CoordinatorHandoff(alias, HostwBundleTests.Target,
                    _ => throw new InvalidOperationException("metadata must not run")).Prepare(request, helper);
            });
            Assert.StartsWith("handoff-path-refused", error.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(root, "handoff")));
        }
        finally { if (Directory.Exists(home)) Directory.Delete(home, recursive: true); }
    }

    internal static string ShortPath(string path)
    {
        var buffer = new char[32768];
        var length = GetShortPathNameW(path, buffer, (uint)buffer.Length);
        Assert.InRange(length, 1u, (uint)buffer.Length - 1);
        return new string(buffer, 0, (int)length);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetShortPathNameW(string path, [Out] char[] shortPath, uint length);
}

public sealed class ShortAliasFactAttribute : FactAttribute
{
    public ShortAliasFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "The genuine 8.3 alias regression requires Windows.";
            return;
        }
        var probe = Directory.CreateTempSubdirectory("ab-o158-short-alias-").FullName;
        try
        {
            if (O158ProbeTests.ShortPath(probe).Equals(probe, StringComparison.OrdinalIgnoreCase))
                Skip = "The temporary filesystem does not provide a distinct 8.3 alias.";
        }
        finally { Directory.Delete(probe); }
    }
}
