using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using AgentBridge.App.Core;
using AgentBridge.HostLauncher;
using Xunit;

public sealed class UpdateCoordinatorStartInfoTests
{
    static UpdateCoordinatorRequest Request()
    {
        var root = Path.Combine(Path.GetTempPath(), "install with spaces");
        var packages = Path.Combine(root, "packages");
        return new(root, packages, Path.Combine(packages, "target release.nupkg"),
            new(PackageDigest.Sha256, new string('D', 64)), "AgentBridgeApp", "0.2.0",
            ["--background", "--profile", "two words"], 11, 123);
    }

    [Fact]
    public void Apply_uses_explicit_package_arguments_without_shell_restarting_or_waiting_for_the_coordinator()
    {
        var request = Request();
        var info = UpdateCoordinatorStartInfo.ApplyStart(request);
        Assert.Equal(Path.Combine(request.Root, "Update.exe"), info.FileName);
        Assert.Equal(request.Root, info.WorkingDirectory);
        Assert.False(info.UseShellExecute);
        Assert.True(info.CreateNoWindow);
        Assert.Equal(["--silent", "apply", "--norestart", "--package", request.Package,
            "--rootDir", request.Root, "--packageDir", request.Packages], info.ArgumentList);
        Assert.DoesNotContain("--wait", info.ArgumentList);
        Assert.Empty(info.Arguments);
    }

    [Fact]
    public void Respawn_uses_the_current_app_and_retains_each_restart_argument_as_one_argument()
    {
        var request = Request();
        var expected = request.RestartArguments.ToArray();
        var info = UpdateCoordinatorStartInfo.AppStart(request);
        request.RestartArguments[2] = "changed after planning";
        Assert.Equal(Path.Combine(request.Root, "current", "AgentBridge.exe"), info.FileName);
        Assert.Equal(Path.Combine(request.Root, "current"), info.WorkingDirectory);
        Assert.False(info.UseShellExecute);
        Assert.True(info.CreateNoWindow);
        Assert.Equal(expected, info.ArgumentList);
        Assert.Empty(info.Arguments);
    }

    [ClosedCoordinatorHelperFact]
    public void A_published_helper_passes_the_shared_closed_bundle_verifier_without_execution()
    {
        var path = Environment.GetEnvironmentVariable(ClosedCoordinatorHelperFactAttribute.Variable)
            ?? throw new InvalidDataException("The closed-helper artifact path disappeared.");
        using var image = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var digest = new PackageDigest(PackageDigest.Sha256, Convert.ToHexString(SHA256.HashData(image)));
        var framework = typeof(UpdateCoordinatorStartInfo).Assembly.GetCustomAttribute<TargetFrameworkAttribute>()
            ?? throw new InvalidDataException("The launcher target framework is unavailable.");
        HostwBundle.Verify(image, digest, framework.FrameworkName + "/" + RuntimeInformation.RuntimeIdentifier);
    }
}

public sealed class ClosedCoordinatorHelperFactAttribute : FactAttribute
{
    public const string Variable = "AGENT_BRIDGE_TEST_CLOSED_HOSTW";
    public ClosedCoordinatorHelperFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Variable)))
            Skip = "Requires a separately published helper artifact; no native executable is run.";
    }
}
