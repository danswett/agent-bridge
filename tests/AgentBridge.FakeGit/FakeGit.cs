using System.Text;

namespace AgentBridge.FakeGit;

public static class FakeGit
{
    public const string Token = "offline-fake-credential";
    public static int Main(string[] args)
    {
        string? Env(string name) => Environment.GetEnvironmentVariable(name);
        var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($"x-access-token:{Token}"));
        var count = int.Parse(Env("GIT_CONFIG_COUNT")!);
        var valid = args.SequenceEqual(new[] { "push", "--quiet", "origin", "HEAD:refs/heads/revert-culprit/offline" }) &&
            Env($"GIT_CONFIG_KEY_{count - 2}") == "http.https://github.com/.extraheader" &&
            Env($"GIT_CONFIG_VALUE_{count - 2}") == "" &&
            Env($"GIT_CONFIG_KEY_{count - 1}") == "http.https://github.com/.extraheader" &&
            Env($"GIT_CONFIG_VALUE_{count - 1}") == $"AUTHORIZATION: basic {basic}" &&
            Env("GIT_TRACE") == "0" && Env("GIT_TRACE2") == "0" &&
            Env("GIT_TRACE2_EVENT") == "0" && Env("GIT_TRACE2_PERF") == "0" &&
            Env("GIT_TRACE2_CONFIG_PARAMS") is null && Env("GIT_TRACE2_ENV_VARS") is null &&
            Env("GIT_TRACE_CURL") is null && Env("GIT_CURL_VERBOSE") is null &&
            Env("GH_TOKEN") is null && Env("GITHUB_TOKEN") is null &&
            Env("GIT_TERMINAL_PROMPT") == "0" && Env("GCM_INTERACTIVE") == "never";
        if (Env("FAKE_GIT_INHERITED") == "1")
            valid &= count == 3 && Env("GIT_CONFIG_KEY_0") == "http.https://github.com/.extraheader" &&
                Env("GIT_CONFIG_VALUE_0") == "AUTHORIZATION: inherited";
        else
            valid &= count == 2;
        if (!valid)
        {
            Console.Error.WriteLine("Fake git rejected the child arguments or environment.");
            return 7;
        }
        if (Env("FAKE_GIT_FAIL") != "1") return 0;
        Console.WriteLine($"{Token} {basic}");
        Console.Error.WriteLine(Convert.ToBase64String(Encoding.ASCII.GetBytes(Token)));
        return 9;
    }
}
