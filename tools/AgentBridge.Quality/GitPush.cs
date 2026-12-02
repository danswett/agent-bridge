using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace AgentBridge.Quality;

static class GitPush
{
    // The factory lets offline tests run a native stand-in, never git or a shell.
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
            // extraheader is a list: reset it before appending this child's credential.
            env[$"GIT_CONFIG_KEY_{count}"] = "http.https://github.com/.extraheader";
            env[$"GIT_CONFIG_VALUE_{count}"] = "";
            env[$"GIT_CONFIG_KEY_{count + 1}"] = "http.https://github.com/.extraheader";
            env[$"GIT_CONFIG_VALUE_{count + 1}"] = $"AUTHORIZATION: basic {basic}";
            env["GIT_CONFIG_COUNT"] = (count + 2).ToString(CultureInfo.InvariantCulture);
            foreach (var key in env.Keys.Where(k => k.StartsWith("GIT_TRACE", StringComparison.OrdinalIgnoreCase)).ToArray())
                env.Remove(key);
            // Explicit zeroes also override trace targets in git's config files.
            foreach (var key in new[] { "GIT_TRACE", "GIT_TRACE2", "GIT_TRACE2_EVENT", "GIT_TRACE2_PERF" })
                env[key] = "0";
            foreach (var key in new[] { "GIT_CURL_VERBOSE", "GH_TOKEN", "GITHUB_TOKEN" })
                env.Remove(key);
            env["GIT_TERMINAL_PROMPT"] = "0";
            env["GCM_INTERACTIVE"] = "never";
            start.ArgumentList.Add("push");
            start.ArgumentList.Add("--quiet");
            start.ArgumentList.Add("origin");
            start.ArgumentList.Add($"HEAD:refs/heads/{branch}");
            using var process = Process.Start(start) ?? throw new InvalidOperationException("git did not start.");
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            var output = stdout.GetAwaiter().GetResult();
            var error = stderr.GetAwaiter().GetResult();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"git push failed with exit code {process.ExitCode}: {output.Trim()} {error.Trim()}");
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException or ArgumentException)
        {
            // Never retain an unmasked inner exception.
            throw new InvalidOperationException(Mask(e.Message));
        }
    }
}
