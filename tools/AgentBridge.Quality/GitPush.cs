using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace AgentBridge.Quality;

static class GitPush
{
    // The factory lets offline tests replace remote lookup and push with a native stand-in.
    internal static void Push(string directory, string branch, string? token, Func<ProcessStartInfo>? create = null)
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("GH_TOKEN is not set, so the revert branch cannot be pushed.");
        var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($"x-access-token:{token}"));
        string Mask(string text) => text.Replace(basic, "***", StringComparison.Ordinal)
            .Replace(Convert.ToBase64String(Encoding.ASCII.GetBytes(token)), "***", StringComparison.Ordinal)
            .Replace(token, "***", StringComparison.Ordinal);
        try
        {
            var start = create?.Invoke() ?? new ProcessStartInfo("git");
            start.WorkingDirectory = directory;
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            start.RedirectStandardInput = true;
            var env = start.Environment;
            // Git applies these after numbered entries; refuse rather than duplicate its quoting parser.
            if (env.TryGetValue("GIT_CONFIG_PARAMETERS", out var parameters) && !string.IsNullOrEmpty(parameters))
                throw new InvalidOperationException("Inherited GIT_CONFIG_PARAMETERS is not supported for authenticated pushes.");
            var count = 0;
            if (env.TryGetValue("GIT_CONFIG_COUNT", out var inherited) && !string.IsNullOrEmpty(inherited) &&
                (!int.TryParse(inherited, NumberStyles.None, CultureInfo.InvariantCulture, out count) || count > int.MaxValue - 2))
                throw new InvalidOperationException("Invalid inherited GIT_CONFIG_COUNT.");
            foreach (var key in env.Keys.Where(k => k.StartsWith("GIT_TRACE", StringComparison.OrdinalIgnoreCase)).ToArray())
                env.Remove(key);
            // Explicit zeroes also override trace targets in git's config files.
            foreach (var key in new[] { "GIT_TRACE", "GIT_TRACE2", "GIT_TRACE2_EVENT", "GIT_TRACE2_PERF" })
                env[key] = "0";
            foreach (var key in new[] { "GIT_CURL_VERBOSE", "GH_TOKEN", "GITHUB_TOKEN" })
                env.Remove(key);
            env["GIT_TERMINAL_PROMPT"] = "0";
            env["GCM_INTERACTIVE"] = "never";
            string Run(params string[] args)
            {
                var prefix = start.ArgumentList.Count;
                foreach (var arg in args) start.ArgumentList.Add(arg);
                using var process = Process.Start(start) ?? throw new InvalidOperationException("git did not start.");
                process.StandardInput.Close();
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                process.WaitForExit();
                var output = stdout.GetAwaiter().GetResult();
                var error = stderr.GetAwaiter().GetResult();
                while (start.ArgumentList.Count > prefix) start.ArgumentList.RemoveAt(start.ArgumentList.Count - 1);
                if (process.ExitCode != 0)
                    throw new InvalidOperationException($"git {args[0]} failed with exit code {process.ExitCode}: {output.Trim()} {error.Trim()}");
                return output;
            }
            // Resolve pushurl and URL rewrites before supplying any credential.
            var urls = Run("remote", "get-url", "--push", "--all", "origin")
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (urls.Length != 1 || !Uri.TryCreate(urls[0], UriKind.Absolute, out var url) ||
                url.Scheme != Uri.UriSchemeHttps || !url.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
                url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0)
                throw new InvalidOperationException("Authenticated pushes require exactly one HTTPS GitHub push URL without user info, query or fragment.");
            // An exact URL wins over owner-path headers; reset the list at that same scope.
            env[$"GIT_CONFIG_KEY_{count}"] = $"http.{urls[0]}.extraheader";
            env[$"GIT_CONFIG_VALUE_{count}"] = "";
            env[$"GIT_CONFIG_KEY_{count + 1}"] = $"http.{urls[0]}.extraheader";
            env[$"GIT_CONFIG_VALUE_{count + 1}"] = $"AUTHORIZATION: basic {basic}";
            env["GIT_CONFIG_COUNT"] = (count + 2).ToString(CultureInfo.InvariantCulture);
            Run("push", "--quiet", "origin", $"HEAD:refs/heads/{branch}");
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException or ArgumentException)
        {
            // Never retain an unmasked inner exception.
            throw new InvalidOperationException(Mask(e.Message));
        }
    }
}
