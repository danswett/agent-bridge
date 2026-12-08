using System.ComponentModel;
using System.Runtime.InteropServices;
namespace AgentBridge.QualityBootstrap;

internal static class BootstrapProgram
{
    static int Main(string[] args) => args.Length > 0 ? RunCommand(args, Console.Out, Console.In)
        : Run(new NativeSource(), Environment.GetEnvironmentVariable, Console.Error,
            OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64);

    internal static int RunCommand(IReadOnlyList<string> args, TextWriter output, TextReader input,
        Func<string, string?>? environment = null)
    {
        if (args.Count == 0 || args[0] != "nuget-mirror-config")
        {
            output.WriteLine("Quality bootstrap: unknown command.");
            return 2;
        }
        return NugetMirrorConfigCommand.Run(args.Skip(1).ToArray(), output, input, environment);
    }

    internal static int Run(IBootstrapSource source, Func<string, string?> environment, TextWriter error, bool windowsX64)
    {
        string Env(string name) => environment(name) ?? "";
        var allowBuild = Env("QUALITY_ALLOW_BUILD");
        try
        {
            if (!windowsX64 || Env("RUNNER_OS") != "Windows" || Env("RUNNER_ARCH") != "X64")
                throw new BootstrapRefusal("platform");
            if (allowBuild is not ("true" or "false") || !Path.IsPathFullyQualified(Env("GITHUB_OUTPUT")) ||
                !Path.IsPathFullyQualified(Env("GITHUB_PATH"))) throw new BootstrapRefusal("input");
            string payload;
            try
            {
                payload = Bootstrap.Get(source, Env("GITHUB_REPOSITORY"), Env("QUALITY_COMMIT"), Env("QUALITY_EKU"), Env("RUNNER_TEMP"));
            }
            catch (BootstrapRefusal e) when (allowBuild == "true" && e.Cause != "input")
            {
                error.WriteLine(e.Message + "; exact-source fallback required");
                return 0;
            }
            File.AppendAllText(Env("GITHUB_OUTPUT"), "directory=" + payload + Environment.NewLine);
            File.AppendAllText(Env("GITHUB_PATH"), payload + Environment.NewLine);
            return 0;
        }
        catch (BootstrapRefusal e) { error.WriteLine(e.Message); return 1; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or System.Security.Cryptography.CryptographicException)
        { error.WriteLine("Quality bootstrap: cause=io"); return 1; }
    }
}
