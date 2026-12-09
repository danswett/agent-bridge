using System.Text;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using AgentBridge.Transport.Tests;
using Xunit;

public sealed class LaunchExitDiagnosticsTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;
    [Fact]
    public async Task An_early_exit_reports_the_code_and_output_in_the_result_and_host_log()
    {
        var (result, fake) = await Exit("runtime module missing\nruntime resolution failed"); Assert.Equal(LaunchOutcome.Failed, result.Outcome);
        Assert.Contains("exit code 42", result.Reason); Assert.Contains("runtime resolution failed", result.Reason);
        Assert.Contains(logged, line => line.Contains("exit code 42") && line.Contains("runtime module missing"));
        Assert.All(logged, line => Assert.DoesNotContain('\n', line)); await fake.Released.Task.WaitAsync(Patience);
    }
    [Fact]
    public async Task Diagnostics_remove_prompt_arguments_credentials_and_control_sequences_before_publication()
    {
        var (result, _) = await Exit("error: secret task instructions\n"
            + "invalid --model private-model\nGITHUB_TOKEN=fixture-credential-value\n"
            + "Bearer fixture-bearer-value\n\u001b[31mruntime failed\u001b[0m\n"
            + "ghp_abcdefghijklmnopqrstuvwxyz0123456789\n"
            + "secret task instruc\ntions", "secret task instructions red redacted red", "private-model");
        var published = result.Reason + string.Join('\n', logged.Where(line => line.Contains("exited before its session registered")));
        foreach (var secret in new[] { "secret task", "instructions", "private-model", "fixture-credential-value",
            "fixture-bearer-value", "ghp_abcdefghijklmnopqrstuvwxyz0123456789" })
        { Assert.DoesNotContain(secret, published); }
        Assert.DoesNotContain("[[redacted]", published); Assert.DoesNotContain('\u001b', published); Assert.Contains("failed", published);
    }
    [Fact]
    public void Key_blocks_and_known_environment_secrets_are_redacted_before_tail_truncation()
    {
        var spec = new StartSpec("fixture.exe", ["-i", "privateword"], app,
            new Dictionary<string, string?> { ["CUSTOM_API_KEY"] = "fixturevalue" });
        var output = "runtime module missing\n-----BEGIN PRIVATE KEY-----\nshortkeymaterial\n-----END PRIVATE KEY-----\n"
            + "fixture\nvalue\npri\nvateword\nnormal failure";
        var result = LaunchExitDiagnostics.Describe((5, output), LaunchExitDiagnostics.PrivateOutput(spec));
        Assert.DoesNotContain("shortkeymaterial", result); Assert.DoesNotContain("fixture", result);
        Assert.DoesNotContain("\npri\n", result); Assert.DoesNotContain("vateword", result);
        Assert.Contains("runtime module missing", result); Assert.Contains("normal failure", result);
        result = LaunchExitDiagnostics.Describe((5, @"Cannot find module C:\runtime\missing.js"), (["a", "to", "c"], []));
        Assert.Contains("Cannot find module", result);
        spec = new StartSpec("fixture.exe", ["user's secret=<>+%~, it's: x", "-c", "mcp_servers.fixture.env.API_KEY=\"!@#$%^&*\"", "--github-token", ")(*&", "-", ".", "/", "-c", "env.TOKEN = '%^&!'", "--config=mcp_servers.fixture.env.API_KEY=\"#$%^&*!@\"", "-c", "mcp_servers.fixture.env={API_KEY=\"&*!@#$%^\"}", "-c", "env={API_KEY=\"\"\"*&^\\\"\"\"%$#@!\"\"\", PASSWORD=\"%$\\\"#@\\\\!\\\"\"}", "-c", "env.API_KEY=\"\\u007e\\u0060\\u007C\\U0000003f\\t\\\\\\u003b\"", "-c", "env={\"\\u0054OKEN\"=\"\\u003c\\u003e{}\"}", "--mcp-config", "{\"mcpServers\":{\"f\":{\"env\":{\"API_KEY\": \"?~/;.\", \"TOKEN\":\"\\ud83d\\udd11!@#\", \"ACCESS KEY\":\"*=!?#~\"}}}}", "-c", "mcp_servers.fixture.env.\"API KEY\"=\"+&!%~^?\""], app);
        result = LaunchExitDiagnostics.Describe((5, "file-not-found app.dll /runtime basic authentication\n!@#$%^&*\n)(*&\n%^&!\n#$%^&*!@\n&*!@#$%^\n*&^\"\"\"%$#@!\n%$\"#@\\!\"\n~`|?\t\\;\n<>{}\n?~/;.\n\U0001F511!@#\n*=!?#~\n+&!%~^?\n<>+%~"), LaunchExitDiagnostics.PrivateOutput(spec)); Assert.Contains("file-not-found app.dll /runtime basic authentication", result); Assert.DoesNotContain("*=!?#~", result); Assert.DoesNotContain("+&!%~^?", result); Assert.DoesNotContain("<>+%~", result); Assert.Equal(15, result!.Split("[redacted]").Length);
    }
    // Assert the work bound directly, without a timing or load test on the shared host.
    [Fact]
    public void Jwt_candidate_scanning_cannot_backtrack_over_wrapped_scrollback()
    {
        var field = typeof(LaunchExitDiagnostics).GetField("JwtCandidate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        var regex = Assert.IsType<System.Text.RegularExpressions.Regex>(Assert.IsAssignableFrom<System.Reflection.FieldInfo>(field).GetValue(null));
        Assert.True(regex.Options.HasFlag(System.Text.RegularExpressions.RegexOptions.NonBacktracking));
        const string ordinary = "Connecting...\nDetecting...\nSystem.IO.File.ReadAllText failed\nMicrosoft.Data.Sqlite.Open\nSystem.Collections.Generic.List\nContoso.App.Run\ne2e.spec.ts"; Assert.Contains(ordinary, LaunchExitDiagnostics.Describe((42, ordinary), ([], [])));
    }
    [Theory]
    [InlineData("http", "alice:orchard")]
    [InlineData("https", "alice")]
    [InlineData("https", ":orchard")]
    [InlineData("https", "al%40ice:or%3Achard")]
    [InlineData("https", "alice:or@chard")]
    [InlineData("http+proxy", "alice:orchard")]
    [InlineData("HTTPS", "alice:password")]
    public async Task Url_userinfo_is_redacted_from_captured_output_and_inherited_environment_before_publication(string scheme, string userinfo)
    {
        var address = $"{scheme}://{userinfo}@proxy.invalid:8080/path"; var expected = $"{scheme}://[redacted]@proxy.invalid:8080/path";
        using var inherited = new Credential(address, "PROXY");
        var (result, _) = await Exit($"launcher --proxy {address}\n{inherited.Name}={Environment.GetEnvironmentVariable(inherited.Name)}\nnormal https://public.invalid/docs");
        Assert.Contains(expected, result.Reason); Assert.Contains("https://public.invalid/docs", result.Reason);
        Assert.Contains(logged, line => line.Contains(expected, StringComparison.Ordinal));
        Assert.DoesNotContain(userinfo + "@", result.Reason + string.Join('\n', logged));
        Assert.Equal(2, Assert.IsType<string>(result.Reason).Split(expected).Length - 1);
    }
    [Theory]
    [InlineData("ht\ntps://alice:orchard@proxy.invalid/path")]
    [InlineData("https:\r\n/\r\n/alice:orchard@proxy.invalid/path")]
    [InlineData("https://ali\nce:or\nchard@proxy.invalid/path")]
    [InlineData("https://alice:orchard\n@proxy.invalid/path")]
    [InlineData("https://alice:o\nrchard@proxy.invalid/path", 16)]
    public void Url_userinfo_is_redacted_across_console_row_wraps(string output, int columns = 0)
    {
        if (columns > 0) { output = Snapshot(output, columns); }
        Assert.Equal("exit code 42; console stdout/stderr:https://[redacted]@proxy.invalid/path",
            LaunchExitDiagnostics.Describe((42, output), ([], []))?.Replace("\r", "").Replace("\n", ""));
    }
    [Theory]
    [InlineData("cobaltwillow", 6)]
    [InlineData("!@#$%^&*", 4)]
    [InlineData("!@#$%^&*()[]{}:;<>?", 15, "API_KEY", 16)]
    [InlineData("!@#$%^&*()[]{}  token", 21, "API_KEY", 16)]
    [InlineData("orchard7", 4, "PWD"), InlineData("!@#$\n%^&*", 4, "DB_PASSWORD", 16)]
    [InlineData("orchard7", 4, "ACCESS_KEY")]
    [InlineData("https://alice:orchard@proxy.invalid/?sig=!@#$%^&*", 16)]
    [InlineData("https://alice:orchard@proxy.invalid/?sig=!@#$%^&*", 16, "API_KEY", 16)]
    public async Task Inherited_credential_values_are_redacted_even_without_the_variable_name_in_output(string value, int split, string suffix = "API_KEY", int columns = 0)
    {
        using var inherited = new Credential(value, suffix);
        var output = $"{inherited.Name}={value}\nauthentication rejected {value}\n{value}\n{value[..split]}\n{value[split..]}\nx{value.ToUpperInvariant()}y\nprefix{value[..split]}\n{value[split..]}suffix\nnormal failure";
        if (columns > 0) { output = Snapshot($"{value[..split]}\n{value[split..]}\n\nnormal failure", columns); }
        var (launch, _) = await Exit(output); var result = launch.Reason + string.Join('\n', logged);
        Assert.DoesNotContain(value.Split(' ')[0], result.Replace("\n", "").Replace(" ", ""), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("!@#$%^&*", result.Replace("\n", "").Replace(" ", ""));
        Assert.DoesNotContain("cobalt", result); Assert.DoesNotContain("willow", result); Assert.Contains("normal failure", result);
    }
    [Theory]
    [InlineData("Bearer \nopaquevalue", "opaquevalue"), InlineData("ghp_0123456789abcdefghijk\nlmnopqrstuvwxyz", "lmnopqrstuvwxyz"), InlineData("Bearer abcdefgh\nijklmnopqrstuv", "ijklmnopqrstuv"), InlineData("GITHUB_TOKEN=\nopaquevalue", "opaquevalue"), InlineData("Authorization: Basic \nYWxpY2U6b3JjaGFyZA==", "YWxpY2U6b3JjaGFyZA=="), InlineData("Bearer abcdefgh\ntoken\nfollowingvalue", "followingvalue"), InlineData("Bear\ner opaquevalue", "opaquevalue")]
    [InlineData("GITHUB_TO\nKEN=opaquevalue", "opaquevalue")]
    [InlineData("gh\np_0123456789abcdefghijklmnopqrstuvwxyz", "0123456789abcdefghijklmnopqrstuvwxyz")]
    [InlineData("abcdefghijklmnopqrstuvwxyz012345abcdefghijklmnopqrstuvwxyz012345", "abcdefghijklmnopqrstuvwxyz012345", 32)]
    [InlineData("Authorization: Bearer abcdefghijklmnopqrstuv rejected by server", "ijklmnopqrstuv", 30)]
    [InlineData("Authorization: Bearer abcdefghij rejected by server", "hij", 29)]
    [InlineData("Bearer opaquevalue rejected by server", "alue", 7)]
    [InlineData("password: hunter2 failed to login", "hunter2", 10)]
    [InlineData("password:  hunter2 failed to login", "hunter2", 11)]
    [InlineData("Authorization: Basic YWxpY2U6b3J rejected by server", "YWxpY2U6b3J", 21), InlineData("Basic YWxpY2U6b3JjaGFyZA== rejected by server", "YWxpY2U6b3JjaGFyZA=="), InlineData("Basic YWxpY2U6b3JjaGFyZA== rejected by server", "jaGFyZA==", 16), InlineData("Basic dT\npw rejected by server", "pw", 16), InlineData("basic cmFpbnk6b3JjaGFyZA==", "cmFpbnk6b3JjaGFyZA=="), InlineData("Basic QTpqamph rejected by server", "QTpqamph"), InlineData("Basic Ojpqamph rejected", "Ojpqamph"), InlineData("Basic YWJjOmQ= rejected by server", "YWJjOmQ"), InlineData("Basic dTpw rejected by server", "dTpw"), InlineData("Basic YTo= rejected", "YTo="), InlineData("Basic dTpw rejected by server", "Tpw", 7), InlineData("Basic  YWxpY2U6b3JjaGFyZA== rejected by server", "YWxpY2U6b3JjaGFyZA==", 7)]
    [InlineData("abcdefghijklmnopqrst\nprivate-model", "private", 20, "private-model")]
    [InlineData("DB_PWD=orchard7 rejected by server", "orchard7", 10)]
    [InlineData("prefixprivatewordsuffix", "privateword", 0, "privateword")]
    [InlineData("prefixprivatewordsuffix", "privateword", 16, "privateword")]
    [InlineData("Bearer orchard7 rejected by server", "orchard7", 0, "Check bearer authentication")]
    [InlineData("authentication failed for eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJmaXh0dXJlIn0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c", "eyJzdWIiOiJmaXh0dXJlIn0")]
    [InlineData("authentication failed for eyJhbGciOiJIUzI1NiJ9.e30.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c", "adQssw5c", 30), InlineData("authentication failed for eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.\neyJzdWIiOiJmaXh0dXJlIn0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c", "SflKxwRJ", 80), InlineData("authentication failed for eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJmaXh0dXJlIn0.\nSflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c", "SflKxwRJ"), InlineData("authentication failed for eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.\neyJzdWIiOiJmaXh0dXJlIn0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c rejected by server", "SflKxwRJ", 80), InlineData("authentication failed for eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.\neyJzdWIiOiJmaXh0dXJlIn0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c rejected by server", "SflKxwRJ"), InlineData("rejected abcdefghijklmnopqrstuvwxyz0123\n456789ABCDEFGHIJKLMNOPQRSTUVWXYZ", "456789ABCD", 80), InlineData("rejected abcdefghijklmnopqrstuvwxyz0123\n456789ABCDEFGHIJKLMNOPQRSTUVWXYZ rejected by server", "456789ABCD", 80), InlineData("abcdefghijklmnopqrstuvwxyz012345\nABCDEFGHIJKLMNOPQRSTUVWXYZ9876 rejected by server", "klmnopqrst", 80), InlineData("authentication failed for eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIi\nOiJmaXh0dXJlIn0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c rejected by server", "SflKxwRJ", 80), InlineData("authentication failed for eyJraWQi\nOiJmaXh0dXJlIn0.eyJzdWIiOiJmaXh0dXJlIn0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c rejected by server", "OiJmaXh0", 120)]
    [InlineData("authentication failed for eyAiYWxnIjogIkhTMjU2IiB9.eyAic3ViIjogImZpeHR1cmUiIH0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c rejected", "adQssw5c"), InlineData("authentication failed for ewoiYWxnIjoiSFMyNTYifQ.eyAic3ViIjogImZpeHR1cmUiIH0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c rejected by server", "ImZpeHR1", 30), InlineData("authentication failed for IHsiYWxnIjoiSFMyNTYifQ.eyAic3ViIjogImZpeHR1cmUiIH0.\nSflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c", "IHsiYWxn"), InlineData("authentication failed.\neyAiYWxnIjogIkhTMjU2IiB9.eyAic3ViIjogImZpeHR1cmUiIH0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c rejected", "adQssw5c"), InlineData("authentication failed for eyAiYWxnIjogIkhTMjU2IiB9.eyAic3ViIjogImZpeHR1cmUiIH0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c", "ImZpeHR1", 26)]
    [InlineData("authentication failed for e30.cGF5.c2ln.e30.Ym9keQ.dGFpbA rejected", "dGFpbA", 16), InlineData("authentication failed for eyJiYWQ.cGF5.c2ln rejected", "c2ln", 16), InlineData("CXsiYWxnIjoibm9uZSJ9.cGF5.c2ln", "c2ln", 16), InlineData("CnsiYWxnIjoibm9uZSJ9.cGF5.c2ln", "c2ln", 16), InlineData("DXsiYWxnIjoibm9uZSJ9.cGF5.c2ln", "c2ln", 16)]
    public async Task Wrapped_credentials_are_redacted_before_result_and_log_publication(string output, string continuation, int columns = 0, string prompt = "")
    {
        output += columns > 0 ? "\n\nnormal failure" : "\nnormal failure";
        if (columns > 0) { output = Snapshot("runtime module missing\n" + output, columns); }
        var (result, _) = await Exit(output, prompt);
        Assert.DoesNotContain(continuation, result.Reason + string.Join('\n', logged)); Assert.Contains("normalfailure", result.Reason?.Replace(" ", ""));
    }
    [Fact]
    public void Console_snapshot_preserves_key_context_above_the_tail_and_redacts_orphaned_key_ends()
    {
        var rows = new[] { "-----BEGIN PRIVATE KEY-----" }.Concat(Enumerable.Repeat("YWJj", 25))
            .Concat(["shortkeytail", "-----END PRIVATE KEY-----", "normal failure"]);
        var output = Snapshot(string.Join('\n', rows), 64); Assert.StartsWith("-----BEGIN PRIVATE KEY-----", output);
        foreach (var text in new[] { output, "shortkeytail\n-----END PRIVATE KEY-----\nnormal failure",
            Snapshot("-----BEGIN PRIV\nATE KEY-----\nshortkeytail\n-----END PRIVAT\nE KEY-----\n\nnormal failure", 16),
            "-----BEGIN PRI\nVATE KEY-----\nshortkeytail\n-----END PRI\nVATE KEY-----\nnormal failure",
            "shortkeytail\n-----END PRI\nVATE KEY-----\nnormal failure", "shortkeytail\n-----END PGP PRIVATE KEY BLOCK\n-----\nnormal failure", "shortkeytail\n-----END RSA PRIVATE KEY\n-----\nnormal failure",
            "-----BEGIN\nPRIVATE KEY-----\nshortkeytail\n-----END\nPRIVATE KEY-----\nnormal failure" })
        {
            var result = LaunchExitDiagnostics.Describe((5, text), ([], []));
            Assert.DoesNotContain("shortkeytail", result); Assert.Contains("normal failure", result);
        }
    }
    [WindowsFact("Session-console pipes require Windows.")]
    [Trait("Category", "Network")]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task The_bootstrap_returns_early_exit_diagnostics_and_releases_capture_on_disconnect_or_timeout()
    {
        using var pipe = SessionConsole.Server(out var name);
        var plan = ConsoleStartup.Command(new("fixture.exe", [], app), name, false, out _)!; var identity = new Started(4242, DateTimeOffset.UtcNow);
        var exchange = SessionConsole.ExchangeAsync(pipe, plan, _ => { }, CancellationToken.None, captureExit: true);
        var exit = new TaskCompletionSource<(int?, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bootstrap = Task.Run(() => SessionConsole.Run(name, _ => identity, diagnostics: _ => exit.Task));
        Assert.Equal(identity, await exchange.WaitAsync(Patience));
        var read = SessionConsole.ReadExitAsync(pipe); exit.SetResult((42, "fixture stderr"));
        Assert.Equal(((int?)42, "fixture stderr"), await read.WaitAsync(Patience));
        Assert.Equal(0, await bootstrap.WaitAsync(Patience));
        using var second = SessionConsole.Server(out name);
        exchange = SessionConsole.ExchangeAsync(second, plan, _ => { }, CancellationToken.None, captureExit: true);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bootstrap = Task.Run(() => SessionConsole.Run(name, _ => identity, diagnostics: async ct =>
        { try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return (0, ""); } finally { cancelled.TrySetResult(); } }));
        await exchange.WaitAsync(Patience); second.Dispose(); await cancelled.Task.WaitAsync(Patience);
        Assert.Equal(0, await bootstrap.WaitAsync(Patience));
        using var timed = SessionConsole.Server(out name);
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(); var observing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        exchange = SessionConsole.ExchangeAsync(timed, plan, _ => { }, CancellationToken.None, captureExit: true);
        bootstrap = Task.Run(() => SessionConsole.Run(name, _ => identity, diagnostics: async ct =>
        { observing.SetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, ct); return (0, ""); }, time: time));
        await exchange.WaitAsync(Patience); await observing.Task.WaitAsync(Patience);
        string? Preflight() => AgentBridge.App.Core.PackageProcesses.Others(app, "default", 1, null, bootstrap.IsCompleted ? [] : [new(identity.ProcessId, "agent-bridge-host", Path.Combine(app, "agent-bridge-host.exe"), "agent-bridge-host.exe --session-console fixture") { StartedAt = identity.StartedAt }]);
        Assert.NotNull(Preflight()); time.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(0, await bootstrap.WaitAsync(Patience)); Assert.Null(Preflight());
    }
    [Theory, InlineData(false, 0), InlineData(false, 1), InlineData(false, 2), InlineData(false, 3), InlineData(false, 4), InlineData(true, 0)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void Diagnostics_disconnect_or_stall_after_capture_selection_preserves_the_handed_off_session(bool disconnectBeforeRegistration, int failure)
    {
        using var transport = new DisconnectedDiagnostics(disconnectBeforeRegistration, failure);
        var resumed = false; var pauses = 0; var counts = new Queue<uint>([1, 1, 0]);
        var result = SessionConsole.Run("fixture", _ => new(4242, DateTimeOffset.UtcNow), () => resumed = true,
            connect: (_, _) => transport, diagnostics: _ => Task.FromResult<(int?, string)>((42, "fixture stderr")), time: transport.Time);
        if (result == 0) { SessionConsole.WaitForSession(() => counts.Dequeue(), () => pauses++); }
        Assert.Equal((disconnectBeforeRegistration ? 1 : 0, !disconnectBeforeRegistration, disconnectBeforeRegistration ? 0 : 2), (result, resumed, pauses));
        Assert.True(transport.PendingRead is null || transport.PendingRead.IsCanceled);
    }
    sealed class DisconnectedDiagnostics(bool early, int failure) : MemoryStream(Encoding.UTF8.GetBytes("{\"Application\":\"fixture.exe\",\"CommandLine\":\"fixture\",\"Hidden\":false,\"Caps\":{},\"CaptureExit\":true}\nregistered\n"))
    {
        int writes; readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<int>? PendingRead; public readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider Time = new();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        { if (early || writes++ > 0 && failure == 0) { throw new IOException("fixture host disconnected"); } if (failure != 4 || writes != 2) { return ValueTask.CompletedTask; } Time.Advance(TimeSpan.FromSeconds(20)); return new(closed.Task.WaitAsync(TimeSpan.FromSeconds(10))); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            Position < Length ? base.ReadAsync(buffer, ct) : failure == 1 ? ValueTask.FromException<int>(new IOException("fixture read disconnected"))
                : new(PendingRead = Task.Delay(Timeout.InfiniteTimeSpan, ct).ContinueWith(_ => 0, ct));
        protected override void Dispose(bool disposing)
        { closed.TrySetResult(); base.Dispose(disposing); if (disposing && writes == 2 && failure is 2 or 3) { writes++; if (failure == 2) { throw new IOException("fixture dispose disconnected"); } throw new ObjectDisposedException("fixture"); } }
    }
    [Theory, InlineData(false), InlineData(true)]
    public async Task Diagnostics_keep_only_twenty_lines_and_four_KiB_of_UTF8(bool wide)
    {
        var output = wide ? new string('\u754c', 6000) + "\nlast failure"
            : string.Join('\n', Enumerable.Range(0, 80).Select(n => $"error line {n}")) + "\nfinal failure";
        var (result, fake) = await Exit(output); Assert.Contains(wide ? "last failure" : "final failure", result.Reason);
        var reason = Assert.IsType<string>(result.Reason);
        var diagnostic = reason[(reason.IndexOf(":\n", StringComparison.Ordinal) + 2)..];
        Assert.True(Encoding.UTF8.GetByteCount(diagnostic) <= 4096); Assert.True(diagnostic.Split('\n').Length <= 20);
        if (!wide) { Assert.DoesNotContain("error line 59", result.Reason); }
        await fake.Released.Task.WaitAsync(Patience);
    }
    static string Snapshot(string output, int columns)
    {
        var buffer = string.Concat(output.Split('\n').SelectMany(line => line.PadRight(1).Chunk(columns)
            .Select(chars => new string(chars).PadRight(columns))));
        return ConsoleStartup.ExitOutput(columns, buffer.Length / columns - 1, (first, count) => buffer.Substring(first, count));
    }
    sealed class Credential : IDisposable
    {
        public readonly string Name;
        public Credential(string value, string suffix) { Name = $"EXIT_{Guid.NewGuid().ToString("N")[..8]}_{suffix}"; Environment.SetEnvironmentVariable(Name, value); }
        public void Dispose() => Environment.SetEnvironmentVariable(Name, null);
    }
    async Task<(LaunchResult, Exiting)> Exit(string output, string prompt = "", string model = "")
    {
        starter.Registers = false; starter.ExitsAtOnce = true;
        var fake = new Exiting(starter, output);
        var launcher = Launcher(Config(c => c with { Agents = new Dictionary<string, AgentConfig> { ["copilot"] = new() { Models = [model] } } }),
            wait: TimeSpan.FromSeconds(4), starterOverride: fake);
        return (await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App", Prompt = prompt, Model = model.Length == 0 ? null : model }, "fixture"), fake);
    }
    sealed class Exiting(IAgentStarter inner, string output) : IAgentStarter
    {
        public readonly TaskCompletionSource Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Unavailable() => inner.Unavailable();
        public string? CommandLine(StartSpec spec, out string? problem) => inner.CommandLine(spec, out problem);
        public Started Start(StartSpec spec) { Assert.True(spec.CaptureExit); return inner.Start(spec); }
        public bool Running(Started started) => inner.Running(started);
        public Task<(int? Code, string Output)> ExitAsync(Started started) => Task.FromResult<(int?, string)>((42, output));
        public void ReleaseDiagnostics(Started started) => Released.TrySetResult();
    }
}
