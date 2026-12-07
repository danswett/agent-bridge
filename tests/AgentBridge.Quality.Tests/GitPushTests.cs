using System.Diagnostics;
using System.Text;
using Fake = AgentBridge.FakeGit.FakeGit;

namespace AgentBridge.Quality.Tests;

public sealed class GitPushTests
{
    static ProcessStartInfo StandIn(bool inherited = false, bool fail = false)
    {
        var start = new ProcessStartInfo("dotnet");
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add("--runtimeconfig");
        start.ArgumentList.Add(Path.ChangeExtension(typeof(GitPushTests).Assembly.Location, ".runtimeconfig.json"));
        start.ArgumentList.Add(typeof(Fake).Assembly.Location);
        // Never allow ambient credentials/configuration to participate in the fixture.
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        if (inherited)
        {
            start.Environment["GIT_CONFIG_COUNT"] = "1";
            start.Environment["GIT_CONFIG_KEY_0"] = "http.https://github.com/.extraheader";
            start.Environment["GIT_CONFIG_VALUE_0"] = "AUTHORIZATION: inherited";
            start.Environment["FAKE_GIT_INHERITED"] = "1";
        }
        foreach (var key in new[] { "GIT_TRACE", "GIT_TRACE2", "GIT_TRACE2_EVENT", "GIT_TRACE2_PERF",
            "GIT_TRACE_CURL", "GIT_TRACE2_CONFIG_PARAMS", "GIT_TRACE2_ENV_VARS", "GIT_CURL_VERBOSE", "GH_TOKEN", "GITHUB_TOKEN" })
            start.Environment[key] = "must-not-reach-git";
        start.Environment["FAKE_GIT_FAIL"] = fail ? "1" : "0";
        return start;
    }

    [Theory, Trait("Category", "Process")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Only_the_push_child_gets_auth_and_failure_output_is_masked(bool inherited, bool fail)
    {
        var names = new[] { "GIT_CONFIG_COUNT", "GIT_CONFIG_KEY_0", "GIT_CONFIG_VALUE_0", "GIT_CONFIG_KEY_1",
            "GIT_CONFIG_VALUE_1", "GIT_CONFIG_KEY_2", "GIT_CONFIG_VALUE_2", "GIT_TRACE2_ENV_VARS", "GH_TOKEN" };
        var before = names.Select(Environment.GetEnvironmentVariable).ToArray();
        void Push() => GitPush.Push(AppContext.BaseDirectory, "revert-culprit/offline", Fake.Token, () => StandIn(inherited, fail));
        if (fail)
        {
            var error = Assert.Throws<InvalidOperationException>(Push);
            Assert.Contains("exit code 9", error.Message, StringComparison.Ordinal);
            Assert.Contains("***", error.Message, StringComparison.Ordinal);
            foreach (var secret in new[] { Fake.Token,
                Convert.ToBase64String(Encoding.ASCII.GetBytes(Fake.Token)),
                Convert.ToBase64String(Encoding.ASCII.GetBytes($"x-access-token:{Fake.Token}")) })
                Assert.DoesNotContain(secret, error.ToString(), StringComparison.Ordinal);
            Assert.Null(error.InnerException);
        }
        else
            Push();
        Assert.Equal(before, names.Select(Environment.GetEnvironmentVariable).ToArray());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void Missing_token_refuses_before_creating_a_child(string? token)
    {
        var started = false;
        Assert.Throws<InvalidOperationException>(() => GitPush.Push("", "", token, () =>
        {
            started = true;
            throw new InvalidOperationException("A child must not be created.");
        }));
        Assert.False(started);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("invalid")]
    [InlineData("2147483647")]
    public void Invalid_inherited_count_fails_closed(string count)
    {
        var start = StandIn();
        start.Environment["GIT_CONFIG_COUNT"] = count;
        var error = Assert.Throws<InvalidOperationException>(() =>
            GitPush.Push(AppContext.BaseDirectory, "revert-culprit/offline", Fake.Token, () => start));
        Assert.Contains("Invalid inherited GIT_CONFIG_COUNT", error.Message, StringComparison.Ordinal);
    }

    [Fact, Trait("Category", "Process")]
    public void Empty_inherited_count_and_parameters_are_treated_as_unset()
    {
        var start = StandIn();
        start.Environment["GIT_CONFIG_COUNT"] = "";
        start.Environment["GIT_CONFIG_PARAMETERS"] = "";
        GitPush.Push(AppContext.BaseDirectory, "revert-culprit/offline", Fake.Token, () => start);
    }

    [Theory, Trait("Category", "Process")]
    [InlineData("https://github.com/offline/")]
    [InlineData("https://github.com/offline/repository.git")]
    public async Task More_specific_inherited_headers_cannot_override_the_supplied_credential(string scope)
    {
        var directory = Directory.CreateTempSubdirectory("git-push-config-").FullName;
        try
        {
            var config = Path.Combine(directory, "global.config");
            File.WriteAllText(config, $"[http \"{scope}\"]\n\textraheader = AUTHORIZATION: inherited\n");
            var start = StandIn();
            start.Environment["GIT_CONFIG_GLOBAL"] = config;
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            GitPush.Push(directory, "revert-culprit/offline", Fake.Token, () => start);
            // Ask real git to select the effective header, without a network request.
            start.FileName = "git";
            start.ArgumentList.Clear();
            foreach (var arg in new[] { "config", "--get-urlmatch", "http.extraheader", Fake.PushUrl })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("git did not start.");
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw;
            }
            Assert.Equal(0, process.ExitCode);
            Assert.Equal("", await error);
            var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($"x-access-token:{Fake.Token}"));
            Assert.Equal($"AUTHORIZATION: basic {basic}", (await output).Trim());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory, Trait("Category", "Process")]
    [InlineData("")]
    [InlineData("https://github.com/offline/one.git\nhttps://github.com/offline/two.git")]
    [InlineData("http://github.com/offline/repository.git")]
    [InlineData("https://example.invalid/offline/repository.git")]
    [InlineData("https://user@github.com/offline/repository.git")]
    public void Ambiguous_or_unsupported_push_urls_refuse_before_supplying_auth(string urls)
    {
        var start = StandIn();
        start.Environment["FAKE_GIT_PUSH_URL"] = urls;
        var error = Assert.Throws<InvalidOperationException>(() =>
            GitPush.Push(AppContext.BaseDirectory, "revert-culprit/offline", Fake.Token, () => start));
        Assert.StartsWith("Authenticated pushes require exactly one HTTPS GitHub push URL", error.Message, StringComparison.Ordinal);
        Assert.False(start.Environment.ContainsKey("GIT_CONFIG_VALUE_0"));
    }

    [Theory]
    [InlineData("'http.extraheader='")]
    [InlineData("'http.https://github.com/.extraheader=AUTHORIZATION: inherited'")]
    [InlineData("'HTTP.EXTRAHEADER'='AUTHORIZATION: inherited'")]
    [InlineData("'core.askpass=offline'")]
    public void Nonempty_inherited_parameters_refuse_before_starting_the_child(string parameters)
    {
        var start = StandIn();
        start.Environment["GIT_CONFIG_PARAMETERS"] = parameters;
        var error = Assert.Throws<InvalidOperationException>(() =>
            GitPush.Push(AppContext.BaseDirectory, "revert-culprit/offline", Fake.Token, () => start));
        Assert.Equal("Inherited GIT_CONFIG_PARAMETERS is not supported for authenticated pushes.", error.Message);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("push", start.ArgumentList);
    }

    [Fact]
    public void Child_start_failures_are_also_masked_without_an_inner_exception()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            GitPush.Push("", "", Fake.Token, () => throw new InvalidOperationException(Fake.Token)));
        Assert.Equal("***", error.Message);
        Assert.Null(error.InnerException);
    }
}
