using System.Collections.Concurrent;
using System.Text.Json;
using AgentBridge.Host.Core.DevBox;
using AgentBridge.Host.Core.Usage;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Keeping a Microsoft Dev Box from hibernating the host out from under itself (#47), ported from
// agent-ha-bridge's tests/test-devbox-keepawake.ps1. A Dev Box pool with stop-on-disconnect
// measures idleness by sessions, not load, so a Dev Box busy running agents hibernates anyway; the
// keep-awake skips or delays that pending stop through Dev Center's user-scoped API.
//
// Nothing here reaches Dev Center, the Azure CLI or the machine's Dev Box agent: the identity comes
// from a fixture settings file, the token from a fake runner, and every HTTP call from a fake Dev
// Center that records it. Every name and address is made up.
public sealed class DevBoxTests : IDisposable
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-30T22:00:00Z");
    static readonly DevBoxIdentity Box = new(new Uri("https://tenant-fake-dc.westus3.devcenter.azure.com"), "FakeProject", "fake-box", "fake-tenant", "fake-user");
    const string Token = "fake-token-never-logged";

    readonly string root = Path.Combine(Path.GetTempPath(), "abdevbox-" + Guid.NewGuid().ToString("N")[..8]);
    readonly List<string> log = [];

    public DevBoxTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
    }

    // A Dev Center that answers as the test says and records every call. Its answers are made the
    // way the service sends them: the actions list, an empty 200 for a lever that worked, and a 400
    // whose error envelope carries the code.
    sealed class FakeDevCenter : IDevCenterHttp
    {
        public readonly ConcurrentQueue<(HttpMethod Method, string Uri, string Token)> Calls = new();
        public Func<HttpMethod, string, Task<DevCenterResponse>> Answer = (_, _) => Task.FromResult(new DevCenterResponse(200, "{}"));

        public Task<DevCenterResponse> SendAsync(HttpMethod method, Uri uri, string token, CancellationToken cancellationToken = default)
        {
            Calls.Enqueue((method, uri.ToString(), token));
            return Answer(method, uri.ToString());
        }

        public List<string> Posts => [.. Calls.Where(c => c.Method == HttpMethod.Post).Select(c => c.Uri)];
    }

    sealed class FakeToken(string? token = Token) : IDevCenterToken
    {
        public int Asked;
        public Task<string> GetAsync(DevBoxIdentity identity, CancellationToken cancellationToken = default)
        {
            Asked++;
            return token is null ? throw new DevBoxException("No Dev Center token. Run 'az login' as this user.") : Task.FromResult(token);
        }
    }

    static DevCenterResponse Actions(params object[] actions) => new(200, JsonSerializer.Serialize(new { value = actions }));

    static object Stop(string? at, string name = "idle-stopondisconnect", string type = "Stop") =>
        at is null ? new { name, actionType = type, sourceType = "Pool" } : new { name, actionType = type, sourceType = "Pool", next = new { scheduledTime = at } };

    static DevCenterResponse Refused(string code) =>
        new(400, JsonSerializer.Serialize(new { status = "Failed", error = new { code = "ValidationError", message = "The request is not valid.", details = new[] { new { code, message = "detail" } } } }));

    // The list for a GET, and the given answer for each lever.
    static Func<HttpMethod, string, Task<DevCenterResponse>> Serving(DevCenterResponse list, Func<string, DevCenterResponse>? post = null) =>
        (method, uri) => Task.FromResult(method == HttpMethod.Get ? list : post?.Invoke(uri) ?? new DevCenterResponse(200, ""));

    Task<KeepAwakeResult> Pass(FakeDevCenter dc, DevBoxIdentity? identity = null, bool dryRun = false, IDevCenterToken? token = null) =>
        KeepAwakePass.RunAsync(identity ?? Box, token ?? new FakeToken(), dc, Now, dryRun, log.Add);

    string AgentSettings(string dataplaneId = "fake-tenant:fake-dc:fakeproject:fake-user:fake-box", string url = "https://tenant-fake-dc.westus3.devcenter.azure.com/", string project = "FakeProject")
    {
        var folder = Path.Combine(root, "agent", Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, DevBoxIdentity.SettingsFile);
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            DevBoxAgent = new { disableIdleDetection = false, metadata = new { devCenterUrl = url, projectName = project, devBoxDataplaneId = dataplaneId, poolName = "fake-pool" } },
        }));
        return path;
    }

    // ---- recognising a Dev Box ----

    [Fact]
    public void The_project_endpoint_and_Dev_Box_name_are_read_from_the_Dev_Box_agents_settings()
    {
        var (identity, problem) = DevBoxIdentity.Read(AgentSettings());

        Assert.Null(problem);
        Assert.Equal("FakeProject", identity!.Project);
        Assert.Equal("fake-box", identity.DevBox);
        Assert.Equal("https://tenant-fake-dc.westus3.devcenter.azure.com/", identity.Endpoint.ToString());
        Assert.Equal("some-other-box", DevBoxIdentity.Read(AgentSettings("t:dc:p:u:some-other-box")).Identity!.DevBox);
    }

    [Fact]
    public void The_newest_of_the_agents_settings_files_is_the_one_read()
    {
        var older = AgentSettings("t:dc:p:u:old-box");
        var newer = AgentSettings("t:dc:p:u:new-box");
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddDays(-1));

        Assert.Equal(newer, DevBoxIdentity.FindSettings(Path.Combine(root, "agent")));
        Assert.Null(DevBoxIdentity.FindSettings(Path.Combine(root, "no-agent-here")));
        Assert.Equal("new-box", DevBoxIdentity.Find(Path.Combine(root, "agent")).Identity!.DevBox);
    }

    [Theory]
    [InlineData("fake-box")]
    [InlineData(":dc:p:user:box")]
    [InlineData("tenant:dc:p::box")]
    public void Identity_without_the_owning_tenant_and_user_fails_visibly(string id)
    {
        var (identity, problem) = DevBoxIdentity.Read(AgentSettings(id));
        Assert.Null(identity);
        Assert.Contains("tenant and owning user", problem);
    }

    // Only a machine without the Dev Box agent is not a Dev Box. One whose agent is installed but
    // whose settings are not found there cannot be kept awake, which must be said, not hidden.
    [Fact]
    public void A_Dev_Box_agent_installed_without_settings_to_find_is_a_problem_not_a_machine_that_is_not_a_Dev_Box()
    {
        Assert.Equal((null, null), DevBoxIdentity.Find(Path.Combine(root, "no-agent-here")));

        var installed = Path.Combine(root, "agent-without-settings");
        Directory.CreateDirectory(Path.Combine(installed, "1.0"));
        var (identity, problem) = DevBoxIdentity.Find(installed);

        Assert.Null(identity);
        Assert.Contains("the Dev Box agent is installed", problem);
        Assert.Contains($"no {DevBoxIdentity.SettingsFile} was found", problem);

        // A folder it may not look at is not a folder that is not there.
        var (denied, why) = DevBoxIdentity.Find(installed, _ => throw new UnauthorizedAccessException("Access to the path is denied."));
        Assert.Null(denied);
        Assert.Contains("could not be checked", why);
        Assert.Contains("Access to the path is denied", why);
    }

    [Fact]
    public void A_machine_without_the_Dev_Box_agent_or_whose_settings_say_too_little_is_not_a_Dev_Box()
    {
        Assert.Equal((null, null), DevBoxIdentity.Read(null));
        Assert.Equal((null, null), DevBoxIdentity.Read(Path.Combine(root, "absent.json")));
        Assert.Null(DevBoxIdentity.Read(AgentSettings(dataplaneId: "")).Identity);
        var broken = Path.Combine(root, "broken.json");
        File.WriteAllText(broken, "{ this is not json");
        var (identity, problem) = DevBoxIdentity.Read(broken);
        Assert.Null(identity);
        // Said rather than silent, so a Dev Box whose agent changed its file is not quietly left to sleep.
        Assert.Contains("could not be read", problem);
    }

    [Theory]
    [InlineData("http://tenant-fake-dc.westus3.devcenter.azure.com/")]
    [InlineData("https://devcenter.azure.com.example.net/")]
    [InlineData("https://example.com/")]
    [InlineData("https://tenant-fake-dc.westus3.devcenter.azure.com/somewhere/else")]
    public void The_users_token_is_never_sent_anywhere_but_Dev_Center_itself(string url)
    {
        var (identity, problem) = DevBoxIdentity.Read(AgentSettings(url: url));

        Assert.Null(identity);
        Assert.Contains("no token is sent", problem);
    }

    // ---- clearing a pending stop ----

    [Fact]
    public async Task A_stop_more_than_24_hours_away_is_already_safe_and_is_not_touched()
    {
        var dc = new FakeDevCenter { Answer = Serving(Actions(Stop("2026-10-03T05:00:00Z"))) };

        var result = await Pass(dc);

        // Only the GET: neither lever may be used out there, and trying would log a failure for what
        // is actually the state worth reaching.
        Assert.Equal(KeepAwakeResult.Safe, result.Outcome);
        var call = Assert.Single(dc.Calls);
        Assert.Equal(HttpMethod.Get, call.Method);
        Assert.Equal("https://tenant-fake-dc.westus3.devcenter.azure.com/projects/FakeProject/users/me/devboxes/fake-box/actions?api-version=2024-02-01", call.Uri);
        Assert.Equal(Token, call.Token);

        // Just past 24 hours is past it, though it rounds to 24.00: neither lever would be accepted,
        // and trying both would report a false blocked.
        var edge = new FakeDevCenter { Answer = Serving(Actions(Stop("2026-10-01T22:00:10Z"))) };
        Assert.Equal(KeepAwakeResult.Safe, (await Pass(edge)).Outcome);
        Assert.Empty(edge.Posts);
    }

    [Fact]
    public async Task A_stop_inside_the_window_is_skipped_and_skip_is_tried_before_delay()
    {
        var dc = new FakeDevCenter { Answer = Serving(Actions(Stop("2026-09-30T23:00:00Z"))) };

        var result = await Pass(dc);

        Assert.Equal(KeepAwakeResult.Skipped, result.Outcome);
        Assert.Equal(["https://tenant-fake-dc.westus3.devcenter.azure.com/projects/FakeProject/users/me/devboxes/fake-box/actions/idle-stopondisconnect:skip?api-version=2024-02-01"], dc.Posts);
    }

    [Fact]
    public async Task A_refused_skip_falls_back_to_delay_asking_for_the_full_8_hours_first()
    {
        var dc = new FakeDevCenter
        {
            Answer = Serving(Actions(Stop("2026-09-30T23:00:00Z")), uri => uri.Contains(":skip?")
                ? Refused("OperationNotSupported")
                : new DevCenterResponse(200, """{"next":{"scheduledTime":"2026-10-01T07:00:00Z"}}""")),
        };

        var result = await Pass(dc);

        // 23:00Z + 8h = 07:00Z the next day.
        Assert.Equal(KeepAwakeResult.Delayed, result.Outcome);
        Assert.Equal("delayed 'idle-stopondisconnect' by 8h to 2026-10-01T07:00:00Z", result.Detail);
        Assert.Equal(2, dc.Posts.Count);
        Assert.Contains(":delay?until=2026-10-01T07:00:00Z&api-version=2024-02-01", dc.Posts[1]);
        // The service's own code, not "400", says why skip was refused.
        Assert.Contains(log, l => l.Contains("skip refused for 'idle-stopondisconnect' (OperationNotSupported); trying delay"));
    }

    [Fact]
    public async Task The_delay_ladder_steps_down_when_the_8_hour_limit_is_already_used_up()
    {
        var dc = new FakeDevCenter
        {
            // Everything past +2h is beyond what the service allows this occurrence.
            Answer = Serving(Actions(Stop("2026-09-30T23:00:00Z")), uri =>
                uri.Contains(":skip?") ? Refused("OperationNotSupported")
                : uri.Contains("until=2026-10-01T01:00:00Z") ? new DevCenterResponse(200, "")
                : Refused("DelayUntilTimeExceedLimit")),
        };

        var result = await Pass(dc);

        Assert.Equal(KeepAwakeResult.Delayed, result.Outcome);
        Assert.Contains("by 2h", result.Detail);
        Assert.Equal(["until=2026-10-01T07:00:00Z", "until=2026-10-01T05:00:00Z", "until=2026-10-01T03:00:00Z", "until=2026-10-01T01:00:00Z"],
            dc.Posts.Skip(1).Select(p => p[(p.IndexOf("until=", StringComparison.Ordinal))..p.IndexOf('&')]));
        Assert.Equal(3, log.Count(l => l.Contains("refused (DelayUntilTimeExceedLimit)")));
    }

    [Fact]
    public async Task A_stop_that_cannot_be_moved_at_all_is_blocked_rather_than_success()
    {
        var dc = new FakeDevCenter { Answer = Serving(Actions(Stop("2026-09-30T23:00:00Z")), _ => Refused("DelayUntilTimeExceedLimit")) };

        var result = await Pass(dc);

        Assert.Equal(KeepAwakeResult.Blocked, result.Outcome);
        Assert.True(result.Alarming);
        Assert.Contains("already as far out as the service allows (DelayUntilTimeExceedLimit)", result.Detail);
        Assert.Equal(1 + 1 + KeepAwakePass.DelayLadder.Length, dc.Calls.Count);
    }

    [Fact]
    public async Task Levers_that_never_reach_Dev_Center_are_blocked_without_blaming_the_services_limit()
    {
        var dc = new FakeDevCenter
        {
            Answer = (m, _) => m == HttpMethod.Get ? Task.FromResult(Actions(Stop("2026-09-30T23:00:00Z"))) : throw new HttpRequestException("connection reset"),
        };

        var result = await Pass(dc);

        Assert.Equal(KeepAwakeResult.Blocked, result.Outcome);
        Assert.DoesNotContain("as far out as the service allows", result.Detail);
        Assert.Contains("the last with connection reset", result.Detail);
    }

    [Fact]
    public async Task A_lock_that_cannot_be_taken_at_all_fails_loudly_rather_than_reading_as_busy()
    {
        var notAFolder = Path.Combine(root, "a-file");
        File.WriteAllText(notAFolder, "");
        var dc = new FakeDevCenter { Answer = Serving(Actions(Stop("2026-09-30T23:00:00Z"))) };
        var service = new KeepAwakeService(new KeepAwakeOptions
        {
            Settings = new DevBoxSettings { KeepAwake = true },
            FindIdentity = () => (Box, null),
            Token = new FakeToken(),
            Http = dc,
            Lock = new FileKeepAwakeLock(Path.Combine(notAFolder, "devbox-keepawake.lock")),
        }, log.Add);

        var result = await service.PassAsync();

        Assert.Equal(KeepAwakeResult.Failed, result.Outcome);
        Assert.Contains("lock could not be taken", result.Detail);
        Assert.Empty(dc.Calls);
    }

    [Fact]
    public async Task A_dry_run_says_what_it_would_clear_without_calling_either_lever()
    {
        var dc = new FakeDevCenter { Answer = Serving(Actions(Stop("2026-09-30T23:00:00Z"))) };

        var result = await Pass(dc, dryRun: true);

        Assert.Equal(KeepAwakeResult.DryRun, result.Outcome);
        Assert.Equal("would clear 'idle-stopondisconnect'", result.Detail);
        Assert.Empty(dc.Posts);
    }

    [Fact]
    public async Task A_machine_that_is_not_a_Dev_Box_does_nothing_and_says_so()
    {
        var dc = new FakeDevCenter();
        var token = new FakeToken();

        var result = await KeepAwakePass.RunAsync(null, token, dc, Now, false, log.Add);

        Assert.Equal(KeepAwakeResult.NotADevBox, result.Outcome);
        Assert.Empty(dc.Calls);
        Assert.Equal(0, token.Asked);
    }

    // The case that made agent-ha-bridge's keep-awake look like it worked while the machine kept
    // hibernating: a pool's Stop action is listed permanently, but carries next only once an
    // occurrence exists, which is only after the last session has gone. While connected, nothing
    // is pending, and that is not a failure.
    [Theory]
    [InlineData("""{"value":[]}""")]
    [InlineData("""{"value":[{"name":"idle-stopondisconnect","actionType":"Stop","sourceType":"Pool"}]}""")]
    [InlineData("""{"value":[{"name":"idle-stopondisconnect","actionType":"Stop","next":{"scheduledTime":""}}]}""")]
    [InlineData("""{"value":[{"name":"idle-stopondisconnect","actionType":"Stop","next":{"scheduledTime":"whenever"}}]}""")]
    [InlineData("""{"value":[{"name":"idle-stopondisconnect","actionType":"Stop","next":null}]}""")]
    public async Task A_Dev_Box_with_nothing_pending_reports_no_action_and_reaches_for_neither_lever(string list)
    {
        var dc = new FakeDevCenter { Answer = Serving(new DevCenterResponse(200, list)) };

        var result = await Pass(dc);

        Assert.Equal(KeepAwakeResult.NoAction, result.Outcome);
        Assert.Equal("no pending stop on fake-box", result.Detail);
        Assert.Equal(HttpMethod.Get, Assert.Single(dc.Calls).Method);
    }

    [Fact]
    public async Task An_unscheduled_stop_does_not_hide_a_scheduled_one_later_in_the_list()
    {
        var dc = new FakeDevCenter { Answer = Serving(Actions(Stop(null), Stop("2026-09-30T23:00:00Z", "scheduled-stop"))) };

        var result = await Pass(dc);

        Assert.Equal(KeepAwakeResult.Skipped, result.Outcome);
        Assert.Contains("/actions/scheduled-stop:skip?", Assert.Single(dc.Posts));
    }

    [Fact]
    public async Task Nothing_but_this_Dev_Boxs_own_Stop_actions_is_ever_moved()
    {
        var dc = new FakeDevCenter { Answer = Serving(Actions(Stop("2026-09-30T23:00:00Z", "repair", "Repair"), Stop("2026-09-30T23:30:00Z", "the-stop", "stop"))) };

        await Pass(dc);

        // The Repair action is left alone, a Stop is matched whatever its case (as PowerShell's -eq),
        // and every call is under users/me for this Dev Box.
        Assert.Contains("/actions/the-stop:skip?", Assert.Single(dc.Posts));
        Assert.All(dc.Calls, c => Assert.StartsWith("https://tenant-fake-dc.westus3.devcenter.azure.com/projects/FakeProject/users/me/devboxes/fake-box/actions", c.Uri));
    }

    [Fact]
    public async Task A_missing_az_login_fails_the_pass_loudly_without_calling_Dev_Center()
    {
        var dc = new FakeDevCenter();
        var runner = new FakeRunner(new CommandResult(true, false, 1, ""));
        var service = Service(dc, token: new AzCliToken(runner, () => @"C:\fake\az.cmd"));

        var result = await service.PassAsync();

        Assert.Equal(KeepAwakeResult.Failed, result.Outcome);
        Assert.Contains("Run 'az login' as this user", result.Detail);
        Assert.Empty(dc.Calls);
        Assert.Contains(log, l => l.Contains("keep-awake: failed:") && l.Contains("MAY HIBERNATE"));
        Assert.True(service.State.Last!.Alarming);
    }

    [Fact]
    public async Task The_token_is_asked_of_the_Azure_CLI_for_Dev_Center_and_never_written_to_the_log()
    {
        var dc = new FakeDevCenter { Answer = Serving(Actions(Stop("2026-09-30T23:00:00Z"))) };
        var token = AccountToken("fake-tenant", "fake-user");
        var runner = new FakeRunner(new CommandResult(true, false, 0, token + "\r\n"));

        var result = await Service(dc, token: new AzCliToken(runner, () => @"C:\fake\az.cmd")).PassAsync();

        Assert.Equal(KeepAwakeResult.Skipped, result.Outcome);
        Assert.Single(runner.Runs);
        var (program, arguments) = runner.Runs[0];
        Assert.Equal(@"C:\fake\az.cmd", program);
        Assert.Equal(["account", "get-access-token", "--tenant", "fake-tenant",
            "--resource", "https://devcenter.azure.com", "--query", "accessToken", "-o", "tsv"], arguments);
        Assert.All(dc.Calls, c => Assert.Equal(token, c.Token));
        Assert.DoesNotContain(log, l => l.Contains(token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Another_default_tenant_cannot_redirect_the_Dev_Boxs_token()
    {
        var owning = AccountToken("fake-tenant", "fake-user");
        var wrong = AccountToken("other-tenant", "other-user");
        var runner = new FakeRunner(new(true, false, 0, wrong))
        {
            Accounts = """[{"id":"other-sub","tenantId":"other-tenant","isDefault":true},{"id":"fake-sub","tenantId":"fake-tenant","isDefault":false}]""",
            Answer = args => new(true, false, 0, args.Contains("fake-sub") ? owning : wrong),
        };
        var dc = new FakeDevCenter { Answer = Serving(Actions()) };
        var identity = DevBoxIdentity.Read(AgentSettings()).Identity!;
        Assert.Equal(KeepAwakeResult.NoAction, (await Pass(dc, identity, token: new AzCliToken(runner, () => "fake-az"))).Outcome);
        Assert.Equal(owning, Assert.Single(dc.Calls).Token);
        Assert.DoesNotContain(runner.Runs, r => r.Arguments.Contains("set") || r.Arguments.Contains("other-sub"));
    }

    [Fact]
    public async Task A_default_account_in_another_tenant_still_delays_a_real_pending_stop_via_the_owning_tenant()
    {
        // The 6293 regression: az's default account is in another tenant and no owning subscription is cached.
        var runner = new FakeRunner(new(true, false, 0, AccountToken("other-tenant", "other-user")))
        {
            Accounts = """[{"id":"other-sub","tenantId":"other-tenant","isDefault":true}]""",
            Answer = args => new(true, false, 0, args.Contains("fake-tenant") ? AccountToken("fake-tenant", "fake-user") : AccountToken("other-tenant", "other-user")),
        };
        var dc = new FakeDevCenter
        {
            Answer = Serving(Actions(Stop("2026-09-30T23:00:00Z")), uri => uri.Contains(":skip?")
                ? Refused("OperationNotSupported")
                : new DevCenterResponse(200, """{"next":{"scheduledTime":"2026-10-01T07:00:00Z"}}""")),
        };
        var result = await Service(dc, token: new AzCliToken(runner, () => "fake-az")).PassAsync();
        Assert.Equal(KeepAwakeResult.Delayed, result.Outcome);
        Assert.Contains(":delay?until=2026-10-01T07:00:00Z", dc.Posts[^1]);
        Assert.Equal(["--tenant", "fake-tenant"], Assert.Single(runner.Runs).Arguments.Skip(2).Take(2));
    }

    [Theory]
    [InlineData("fake-tenant", "someone-else")]
    [InlineData("other-tenant", "fake-user")]
    [InlineData("", "")]
    public async Task A_token_not_for_the_boxs_owning_identity_is_never_sent(string tenant, string user)
    {
        var token = tenant.Length == 0 ? "not-a-token" : AccountToken(tenant, user);
        var dc = new FakeDevCenter();
        var result = await Service(dc, token: new AzCliToken(new FakeRunner(new(true, false, 0, token)), () => "fake-az")).PassAsync();
        Assert.Equal(KeepAwakeResult.Failed, result.Outcome);
        Assert.Empty(dc.Calls);
        Assert.DoesNotContain(log, l => l.Contains(token, StringComparison.Ordinal));
    }

    static string AccountToken(string tenant, string user) => "fake." + Part(new { tid = tenant, oid = user }) + ".fake";

    static string Part(object value) => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [Theory]
    [InlineData("fake-user", "fake-user", KeepAwakeResult.NoAction)]
    [InlineData("other-user", "fake-user", KeepAwakeResult.Failed)]
    [InlineData("fake-user", "other-user", KeepAwakeResult.Failed)]
    public async Task An_encrypted_Dev_Center_token_is_sent_only_when_the_account_proves_the_owner_before_and_after(string before, string after, string outcome)
    {
        var encrypted = Encrypted;
        var checks = new Queue<string>([before, after]);
        var runner = new FakeRunner(new(true, false, 0, encrypted + "\r\n"))
        { Accounts = "[]", Answer = a => new(true, false, 0, a.Contains(AzCliToken.OwnerCheckResource) ? AccountToken("fake-tenant", checks.Dequeue()) : encrypted + "\r\n") };
        var dc = new FakeDevCenter { Answer = Serving(Actions()) };
        var result = await Service(dc, token: new AzCliToken(runner, () => "fake-az")).PassAsync();
        Assert.Equal(outcome, result.Outcome);
        Assert.All(dc.Calls, c => Assert.Equal(encrypted, c.Token));
        Assert.Equal(outcome == KeepAwakeResult.Failed, dc.Calls.Count == 0);
        Assert.All(runner.Runs.Where(r => r.Arguments[1] == "get-access-token"), r => Assert.Equal(["--tenant", "fake-tenant"], r.Arguments.Skip(2).Take(2)));
        if (outcome == KeepAwakeResult.Failed) { Assert.Contains("tenant token owner check exit=0 class=tenant-mismatch", result.Detail); }
    }

    // #6836: az 2.94.1 (a fleet Dev Box, Dec 11) prints a JWE, five parts, whose claims only Dev Center can read. Values redacted.
    static readonly string Encrypted = Part(new { alg = "RSA-OAEP", enc = "A128CBC-HS256", zip = "DEF" }) + ".key.iv.ciphertext.tag";

    [Fact]
    public async Task An_encrypted_subscription_token_is_sent_when_that_subscription_proves_the_owner()
    {
        var runner = new FakeRunner(new(true, false, 0, Encrypted)) { Answer = a => new(true, false, 0,
            a.Contains(AzCliToken.OwnerCheckResource) ? AccountToken("fake-tenant", a.Contains("--subscription") ? "fake-user" : "other-user") : Encrypted + "\r\n") };
        var dc = new FakeDevCenter { Answer = Serving(Actions()) };
        Assert.Equal(KeepAwakeResult.NoAction, (await Service(dc, token: new AzCliToken(runner, () => "fake-az")).PassAsync()).Outcome);
        Assert.Equal(Encrypted, Assert.Single(dc.Calls).Token);
        Assert.Equal(4, runner.Runs.Count(r => r.Arguments.Contains("fake-sub")));
    }

    [Fact]
    public async Task Unreadable_token_output_stops_at_once_and_says_it_is_not_a_login_problem()
    {
        var runner = new FakeRunner(new(true, false, 0, "garbled output\r\n"));
        var result = await Service(new FakeDevCenter(), token: new AzCliToken(runner, () => "fake-az")).PassAsync();
        Assert.Equal(KeepAwakeResult.Failed, result.Outcome);
        Assert.Single(runner.Runs);
        Assert.Contains("tenant token exit=0 class=parse-error", result.Detail);
        Assert.Contains("not a login problem", result.Detail);
        Assert.DoesNotContain("Run 'az login'", result.Detail);
    }

    [Fact]
    public async Task The_matching_default_account_needs_only_one_az_call_even_without_cached_subscriptions()
    {
        var runner = new FakeRunner(new(true, false, 0, AccountToken(Box.TenantId, Box.UserObjectId))) { Accounts = "[]" };
        var dc = new FakeDevCenter { Answer = Serving(Actions()) };
        Assert.Equal(KeepAwakeResult.NoAction, (await Service(dc, token: new AzCliToken(runner, () => "fake-az")).PassAsync()).Outcome);
        Assert.Equal("get-access-token", Assert.Single(runner.Runs).Arguments[1]);
        Assert.DoesNotContain("--subscription", runner.Runs[0].Arguments);
        Assert.Equal(Box.TenantId, runner.Runs[0].Arguments[runner.Runs[0].Arguments.ToList().IndexOf("--tenant") + 1]);
    }

    [Fact]
    public async Task A_tenant_token_for_another_user_is_refused_with_a_plain_mismatch_line()
    {
        const string tenant = "11111111-1111-1111-1111-111111111111", owner = "22222222-2222-2222-2222-222222222222";
        const string other = "44444444-4444-4444-4444-444444444444";
        var runner = new FakeRunner(new(true, false, 0, AccountToken(tenant, other))) { Accounts = "[]" };
        var dc = new FakeDevCenter();
        var result = await Pass(dc, Box with { TenantId = tenant, UserObjectId = owner }, token: new AzCliToken(runner, () => "fake-az"));
        Assert.Equal(KeepAwakeResult.Failed, result.Outcome);
        Assert.Empty(dc.Calls);
        Assert.Contains($"tenant token exit=0 class=tenant-mismatch tenant={tenant} oid={other}", result.Detail);
        Assert.Contains("can never match the owner", result.Detail);
        Assert.Contains($"expected tenant={tenant} oid={owner}", result.Detail);
    }

    [Theory]
    [InlineData(true, false, 1, "", "exit=1 class=az-error")]
    [InlineData(true, false, 0, "", "exit=0 class=no-token")]
    [InlineData(true, false, 0, "garbled output\r\n", "exit=0 class=parse-error")]
    [InlineData(true, false, 0, "a.not-base64!.c", "exit=0 class=parse-error")]
    [InlineData(true, true, -1, "", "class=timeout")]
    [InlineData(false, false, -1, "", "class=not-started")]
    public async Task A_failed_tenant_token_logs_its_exit_code_and_class_not_unavailable(bool ran, bool timedOut, int exit, string output, string expected)
    {
        var runner = new FakeRunner(new(ran, timedOut, exit, output)) { Accounts = "[]" };
        var dc = new FakeDevCenter();
        var result = await Service(dc, token: new AzCliToken(runner, () => "fake-az")).PassAsync();
        Assert.Equal(KeepAwakeResult.Failed, result.Outcome);
        Assert.Empty(dc.Calls);
        Assert.Contains("tenant token " + expected, result.Detail);
        Assert.DoesNotContain("found tenant=unavailable", result.Detail);
        Assert.Contains(log, l => l.Contains("failed:") && l.Contains(expected));
    }

    [Fact]
    public async Task Only_five_distinct_nondefault_subscriptions_are_tried_after_a_mismatched_default()
    {
        var accounts = new[] { new { id = "default-sub", tenantId = Box.TenantId, isDefault = true } }
            .Concat(Enumerable.Range(0, 20).SelectMany(i => Enumerable.Repeat(new { id = $"sub-{i}", tenantId = Box.TenantId, isDefault = false }, 2)));
        var runner = new FakeRunner(new(true, false, 0, AccountToken(Box.TenantId, "another-user")))
        { Accounts = JsonSerializer.Serialize(accounts) };
        var dc = new FakeDevCenter();
        var result = await Service(dc, token: new AzCliToken(runner, () => "fake-az")).PassAsync();
        Assert.Equal(KeepAwakeResult.Failed, result.Outcome);
        Assert.Equal(7, runner.Runs.Count);
        Assert.Equal(5, runner.Runs.Count(r => r.Arguments.Contains("--subscription")));
        Assert.Equal(Enumerable.Range(0, 5).Select(i => $"sub-{i}"),
            runner.Runs.Where(r => r.Arguments.Contains("--subscription")).Select(r => r.Arguments[3]));
        Assert.DoesNotContain(runner.Runs, r => r.Arguments.Contains("default-sub") || r.Arguments.Contains("sub-5"));
        Assert.Empty(dc.Calls);
        Assert.Contains("cap", result.Detail);
    }

    [Fact]
    public async Task Identity_failure_names_only_expected_and_found_ids_not_untrusted_claim_text_or_tokens()
    {
        const string tenant = "11111111-1111-1111-1111-111111111111", owner = "22222222-2222-2222-2222-222222222222";
        const string foundTenant = "33333333-3333-3333-3333-333333333333", foundUser = "44444444-4444-4444-4444-444444444444";
        var wrong = AccountToken(foundTenant, foundUser);
        var runner = new FakeRunner(new(true, false, 0, wrong)) { Accounts = "[]" };
        var dc = new FakeDevCenter();
        var result = await Pass(dc, Box with { TenantId = tenant, UserObjectId = owner }, token: new AzCliToken(runner, () => "fake-az"));
        Assert.Equal(KeepAwakeResult.Failed, result.Outcome);
        foreach (var id in new[] { tenant, owner, foundTenant, foundUser }) { Assert.Contains(id, result.Detail); }
        Assert.Contains("cannot match", result.Detail);
        Assert.DoesNotContain(wrong, result.Detail);
        var untrusted = AccountToken("claim-text-must-not-be-logged", "nor-this");
        runner.Answer = _ => new(true, false, 0, untrusted);
        result = await Pass(dc, Box, token: new AzCliToken(runner, () => "fake-az"));
        Assert.DoesNotContain("claim-text-must-not-be-logged", result.Detail);
        Assert.DoesNotContain("nor-this", result.Detail);
        Assert.Empty(dc.Calls);
    }

    [Theory]
    [InlineData("tenant token", false)]
    [InlineData("account list", false)]
    [InlineData("subscription token", false)]
    [InlineData("Dev Center", false)]
    [InlineData("Dev Center skip", false)]
    [InlineData("Dev Center delay", false)]
    [InlineData("Dev Center immediate", false)]
    [InlineData("tenant token", true)]
    [InlineData("account list", true)]
    [InlineData("subscription token", true)]
    [InlineData("Dev Center", true)]
    [InlineData("Dev Center immediate", true)]
    public async Task One_deadline_ends_an_unresponsive_pass_or_dry_run_and_releases_the_next_pass(string stage, bool dryRun)
    {
        var clock = new FakeTimeProvider(Now);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var httpPending = new TaskCompletionSource<DevCenterResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var owning = AccountToken(Box.TenantId, Box.UserObjectId);
        var elapsed = 0;
        var runner = new FakeRunner(new(true, false, 0, owning))
        {
            AsyncAnswer = args =>
            {
                var step = args[1] == "list" ? "account list" : args.Contains("--subscription") ? "subscription token" : "tenant token";
                if (step == stage) { reached.TrySetResult(); return pending.Task; }
                clock.Advance(TimeSpan.FromSeconds(20));
                elapsed += 20;
                return Task.FromResult(new CommandResult(true, false, 0, step == "account list"
                    ? """[{"id":"fake-sub","tenantId":"fake-tenant"}]""" : stage.StartsWith("Dev Center", StringComparison.Ordinal) ? owning : AccountToken(Box.TenantId, "other-user")));
            },
        };
        var dc = new FakeDevCenter
        {
            Answer = (method, uri) =>
            {
                if (stage == "Dev Center immediate")
                {
                    reached.TrySetResult();
                    clock.Advance(TimeSpan.FromSeconds(60 - elapsed));
                    elapsed = 60;
                    return Task.FromResult(Actions());
                }
                if (stage == "Dev Center" || (method == HttpMethod.Post &&
                    (stage == "Dev Center skip" || stage == "Dev Center delay" && uri.Contains(":delay?"))))
                { reached.TrySetResult(); return httpPending.Task; }
                return Task.FromResult(method == HttpMethod.Get ? Actions(Stop("2026-09-30T23:00:00Z")) : Refused("OperationNotSupported"));
            },
        };
        await using var service = Service(dc, token: new AzCliToken(runner, () => "fake-az"), deadlineTime: clock);
        var pass = service.PassAsync(dryRun);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(60 - elapsed));
        var result = await pass.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(KeepAwakeResult.Failed, result.Outcome);
        Assert.Contains("deadline", result.Detail);
        Assert.Contains(stage.Replace(" immediate", "", StringComparison.Ordinal), result.Detail);
        Assert.Contains(log, l => l.Contains("failed:") && l.Contains("deadline"));
        pending.TrySetResult(new(true, false, 0, owning));
        httpPending.TrySetResult(Actions());
        runner.AsyncAnswer = null;
        dc.Answer = Serving(Actions());
        Assert.Equal(KeepAwakeResult.NoAction, (await service.PassAsync()).Outcome);
        Assert.False(service.State.MayHibernate);
        Assert.Equal(stage == "Dev Center skip" ? 1 : stage == "Dev Center delay" ? 2 : 0, dc.Posts.Count);
    }

    [Fact]
    public async Task Caller_cancellation_stays_cancellation_and_a_late_token_cannot_start_HTTP()
    {
        var pending = new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new FakeRunner(new(true, false, 0, AccountToken(Box.TenantId, Box.UserObjectId))) { AsyncAnswer = _ => pending.Task };
        var dc = new FakeDevCenter { Answer = Serving(Actions()) };
        await using var service = Service(dc, token: new AzCliToken(runner, () => "fake-az"));
        using var cancel = new CancellationTokenSource();
        var pass = service.PassAsync(cancellationToken: cancel.Token);
        Assert.Single(runner.Runs);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pass.WaitAsync(TimeSpan.FromSeconds(5)));
        pending.SetResult(new(true, false, 0, AccountToken(Box.TenantId, Box.UserObjectId)));
        runner.AsyncAnswer = null;
        Assert.Equal(KeepAwakeResult.NoAction, (await service.PassAsync()).Outcome);
        Assert.Single(dc.Calls);
    }

    [Fact]
    public async Task Accounts_in_the_same_tenant_are_matched_to_the_boxs_owning_user()
    {
        var runner = new FakeRunner(new(true, false, 0, "unused"))
        {
            Accounts = """[{"id":"wrong-user-sub","tenantId":"fake-tenant"},{"id":"fake-sub","tenantId":"fake-tenant"}]""",
            Answer = args => new(true, false, 0, AccountToken("fake-tenant", args.Contains("fake-sub") ? "fake-user" : "another-user")),
        };
        var dc = new FakeDevCenter { Answer = Serving(Actions()) };
        Assert.Equal(KeepAwakeResult.NoAction, (await Service(dc, token: new AzCliToken(runner, () => "fake-az")).PassAsync()).Outcome);
        Assert.Equal(AccountToken("fake-tenant", "fake-user"), Assert.Single(dc.Calls).Token);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("not-json")]
    [InlineData("""[{"id":"other-sub","tenantId":"other-tenant"}]""")]
    public async Task An_absent_or_unreadable_owning_account_never_accepts_a_mismatched_default(string accounts)
    {
        var runner = new FakeRunner(new(true, false, 0, AccountToken("other-tenant", "other-user"))) { Accounts = accounts };
        var dc = new FakeDevCenter();
        Assert.Equal(KeepAwakeResult.Failed, (await Service(dc, token: new AzCliToken(runner, () => "fake-az")).PassAsync()).Outcome);
        Assert.Empty(dc.Calls);
        Assert.Equal(2, runner.Runs.Count);
    }

    [Fact]
    public async Task No_Azure_CLI_at_all_is_a_failure_that_says_what_to_install()
    {
        var result = await Service(new FakeDevCenter(), token: new AzCliToken(new FakeRunner(new CommandResult(true, false, 0, Token)), () => null)).PassAsync();

        Assert.Equal(KeepAwakeResult.Failed, result.Outcome);
        Assert.Contains("Azure CLI (az) was not found", result.Detail);
    }

    [Fact]
    public async Task Dev_Center_refusing_the_list_is_a_failure_naming_the_services_code()
    {
        var dc = new FakeDevCenter { Answer = Serving(new DevCenterResponse(401, """{"error":{"code":"Unauthorized"}}""")) };

        var result = await Pass(dc);

        Assert.Equal(KeepAwakeResult.Failed, result.Outcome);
        Assert.Contains("(Unauthorized)", result.Detail);
    }

    // ---- one pass at a time, and never beside agent-ha-bridge's own ----

    [Fact]
    public async Task A_second_pass_while_one_is_running_is_busy_and_makes_no_Dev_Center_call()
    {
        var listed = new TaskCompletionSource<DevCenterResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dc = new FakeDevCenter { Answer = (m, _) => m == HttpMethod.Get ? listed.Task : Task.FromResult(new DevCenterResponse(200, "")) };
        // Two hosts of this user (two profiles) share the lock file.
        var first = Service(dc);
        var second = Service(dc);

        var running = first.PassAsync();
        await Until(() => !dc.Calls.IsEmpty, "the first pass's list");
        var result = await second.PassAsync();
        listed.SetResult(Actions(Stop("2026-09-30T23:00:00Z")));

        Assert.Equal(KeepAwakeResult.Busy, result.Outcome);
        Assert.Equal(KeepAwakeResult.Skipped, (await running).Outcome);
        Assert.Single(dc.Calls, c => c.Method == HttpMethod.Get);
        // Once it is done, the next pass runs.
        Assert.Equal(KeepAwakeResult.Skipped, (await second.PassAsync()).Outcome);
    }

    [Fact]
    public async Task A_pass_takes_every_lock_or_none_and_lets_go_of_those_it_took()
    {
        var dc = new FakeDevCenter { Answer = Serving(Actions()) };
        var file = new FileKeepAwakeLock(Path.Combine(root, "devbox-keepawake.lock"));
        IDisposable? legacyPass = null;
        var service = new KeepAwakeService(new KeepAwakeOptions
        {
            Settings = new DevBoxSettings { KeepAwake = true },
            FindIdentity = () => (Box, null),
            Token = new FakeToken(),
            Http = dc,
            // As the host holds agent-ha-bridge's pass mutex: unavailable while a pass of it runs.
            Lock = new KeepAwakeLocks(file, new DelegateKeepAwakeLock(() => legacyPass is null ? new MemoryStream() : null)),
        }, log.Add);

        legacyPass = new MemoryStream();
        Assert.Equal(KeepAwakeResult.Busy, (await service.PassAsync()).Outcome);
        Assert.Empty(dc.Calls);
        // The lock file was let go again, not held by the pass that did not run.
        using (var free = file.TryTake()) { Assert.NotNull(free); }

        legacyPass = null;
        Assert.Equal(KeepAwakeResult.NoAction, (await service.PassAsync()).Outcome);
    }

    [Fact]
    public async Task A_host_stands_back_while_agent_ha_bridges_own_keep_awake_is_on_and_asks_for_nothing()
    {
        var dc = new FakeDevCenter { Answer = Serving(Actions(Stop("2026-09-30T23:00:00Z"))) };
        var token = new FakeToken();
        KeepAwakeOwner? owner = new("agent-ha-bridge's own Dev Box keep-awake is on here (task AgentBridgeDevBoxKeepAwake_0123 (enabled))");
        var service = Service(dc, token: token, agentHaBridge: () => owner);

        var result = await service.PassAsync();

        Assert.Equal(KeepAwakeResult.StoodBack, result.Outcome);
        Assert.Equal(owner.Reason, result.Detail);
        // agent-ha-bridge keeps it awake: nothing to raise.
        Assert.False(result.Alarming);
        Assert.Empty(dc.Calls);
        Assert.Equal(0, token.Asked);
        // Once migrate has disabled that task, the host keeps the Dev Box awake itself.
        owner = null;
        Assert.Equal(KeepAwakeResult.Skipped, (await service.PassAsync()).Outcome);
    }

    // After migrate the task is disabled; if Task Scheduler then cannot be read, standing back is
    // only caution, with nothing known to keep the Dev Box awake: that must not pass silently.
    [Fact]
    public async Task Standing_back_because_Task_Scheduler_could_not_be_read_is_an_alarm_not_a_quiet_stand_back()
    {
        var dc = new FakeDevCenter { Answer = Serving(Actions(Stop("2026-09-30T23:00:00Z"))) };
        var service = Service(dc, agentHaBridge: () => new("Task Scheduler could not be read", Known: false));

        var first = await service.PassAsync();
        var second = await service.PassAsync();

        Assert.Equal(KeepAwakeResult.StoodBack, first.Outcome);
        Assert.True(first.Alarming);
        Assert.True(service.State.Last!.Alarming);
        Assert.Empty(dc.Calls);
        // Said every pass, not once.
        Assert.Equal(2, log.Count(l => l.StartsWith("keep-awake: stood-back:", StringComparison.Ordinal) && l.EndsWith("THIS DEV BOX MAY HIBERNATE WHEN DISCONNECTED", StringComparison.Ordinal)));
        Assert.True(second.Alarming);
    }

    // ---- when passes run ----

    [Fact]
    public async Task A_first_pass_runs_soon_after_the_host_starts_and_then_one_every_interval()
    {
        var time = new FakeTimeProvider(Now);
        var dc = new FakeDevCenter { Answer = Serving(Actions()) };
        await using var service = Service(dc, time: time, settings: new DevBoxSettings { KeepAwake = true, IntervalMinutes = 15 });

        service.Start();
        await Until(() => service.State.NextAt is not null, "the first pass to be scheduled");
        Assert.Equal(Now.AddSeconds(30), service.State.NextAt);
        Assert.Empty(dc.Calls);

        time.Advance(TimeSpan.FromSeconds(30));
        await Until(() => dc.Calls.Count == 1, "the first pass");
        await Until(() => service.State.NextAt == Now.AddSeconds(30).AddMinutes(15), "the next pass to be scheduled");
        Assert.Equal(KeepAwakeResult.NoAction, service.State.Last!.Outcome);

        time.Advance(TimeSpan.FromMinutes(14));
        await Task.Delay(100);
        Assert.Single(dc.Calls);
        time.Advance(TimeSpan.FromMinutes(1));
        await Until(() => dc.Calls.Count == 2, "the second pass");
    }

    // The clock moves after the service has read it but before its timer is registered (#241): the
    // pass is due and must still run, not wait a further interval on a clock nobody advances again.
    [Fact]
    public async Task A_pass_comes_due_when_the_clock_moves_just_before_its_timer_is_registered()
    {
        var time = new AdvancesBeforeFirstTimer(Now, TimeSpan.FromSeconds(30));
        var dc = new FakeDevCenter { Answer = Serving(Actions()) };
        await using var service = Service(dc, time: time, settings: new DevBoxSettings { KeepAwake = true, IntervalMinutes = 15 });

        service.Start();

        await Until(() => dc.Calls.Count == 1, "the first pass");
    }

    // Short of due: the timer must be due when the rest of the time has passed, not a full wait
    // after the clock's later reading.
    [Fact]
    public async Task A_pass_comes_due_when_the_clock_moves_part_way_before_its_timer_is_registered()
    {
        var time = new AdvancesBeforeFirstTimer(Now, TimeSpan.FromSeconds(10));
        var dc = new FakeDevCenter { Answer = Serving(Actions()) };
        await using var service = Service(dc, time: time, settings: new DevBoxSettings { KeepAwake = true, IntervalMinutes = 15 });

        service.Start();
        await Until(() => service.State.NextAt is not null, "the first pass to be scheduled");
        await time.Armed.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, time.Timers);
        time.Advance(service.State.NextAt!.Value - time.GetUtcNow());

        await Until(() => dc.Calls.Count == 1, "the first pass");
    }

    sealed class AdvancesBeforeFirstTimer(DateTimeOffset start, TimeSpan by) : FakeTimeProvider(start)
    {
        int moved;
        int timers;
        readonly TaskCompletionSource armed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Timers => Volatile.Read(ref timers);
        public Task Armed => armed.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (Interlocked.Exchange(ref moved, 1) == 0) { Advance(by); }
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref timers);
            return new ArmedTimer(timer, armed);
        }
        sealed class ArmedTimer(ITimer timer, TaskCompletionSource armed) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                var changed = timer.Change(dueTime, period);
                if (dueTime > TimeSpan.Zero) { armed.TrySetResult(); }
                return changed;
            }
            public void Dispose() => timer.Dispose();
            public ValueTask DisposeAsync() => timer.DisposeAsync();
        }
    }

    [Fact]
    public async Task Keep_awake_turned_off_runs_no_pass_and_turned_on_runs_one_at_once()
    {
        var time = new FakeTimeProvider(Now);
        var dc = new FakeDevCenter { Answer = Serving(Actions()) };
        await using var service = Service(dc, time: time, settings: new DevBoxSettings { KeepAwake = false });
        var changes = 0;
        service.Changed += () => Interlocked.Increment(ref changes);

        service.Start();
        time.Advance(TimeSpan.FromMinutes(31));
        await Task.Delay(100);
        Assert.Empty(dc.Calls);
        Assert.Null(service.State.NextAt);

        service.Enabled = true;

        await Until(() => dc.Calls.Count == 1, "a pass as soon as it is turned on");
        Assert.True(service.State.Enabled);
        Assert.True(changes > 0);
    }

    [Fact]
    public async Task A_Dev_Box_whose_agent_settings_cannot_be_used_fails_loudly_every_pass_and_is_kept_awake_once_they_can_be()
    {
        var time = new FakeTimeProvider(Now);
        var dc = new FakeDevCenter { Answer = Serving(Actions(Stop("2026-09-30T23:00:00Z"))) };
        // The Dev Box agent rewriting its file as the host starts at logon, or a shape not known.
        var readable = false;
        await using var service = new KeepAwakeService(new KeepAwakeOptions
        {
            Settings = new DevBoxSettings { KeepAwake = true },
            FindIdentity = () => readable ? (Box, null) : (null, "appsettings.Production.json could not be read (in use)"),
            Token = new FakeToken(),
            Http = dc,
            Lock = new FileKeepAwakeLock(Path.Combine(root, "devbox-keepawake.lock")),
            Time = time,
        }, m => { lock (log) { log.Add(m); } });

        service.Start();
        // Still a Dev Box for the status, so the app shows the setting and the alarm.
        Assert.True(service.State.IsDevBox);
        Assert.Contains("could not be read", service.State.Problem);
        await Until(() => service.State.NextAt is not null, "the first pass to be scheduled");
        time.Advance(TimeSpan.FromSeconds(30));
        await Until(() => service.State.Last is not null, "the first pass");
        Assert.Equal(KeepAwakeResult.Failed, service.State.Last!.Outcome);
        Assert.True(service.State.Last.Alarming);
        Assert.Empty(dc.Calls);
        // Every pass says it, not once.
        Assert.Equal(KeepAwakeResult.Failed, (await service.PassAsync()).Outcome);
        lock (log) { Assert.Equal(2, log.Count(l => l.StartsWith("keep-awake: failed:", StringComparison.Ordinal) && l.EndsWith("MAY HIBERNATE WHEN DISCONNECTED", StringComparison.Ordinal))); }

        readable = true;
        await Until(() => service.State.NextAt == Now.AddSeconds(30).AddMinutes(15), "the next pass to be scheduled");
        time.Advance(TimeSpan.FromMinutes(15));

        await Until(() => service.State.Last?.Outcome == KeepAwakeResult.Skipped, "the stop skipped");
        Assert.True(service.State.IsDevBox);
        Assert.Null(service.State.Problem);
    }

    [Fact]
    public void An_interval_that_could_outlast_the_shortest_grace_Dev_Box_offers_is_capped_at_30_minutes()
    {
        static (DevBoxSettings, IReadOnlyList<string>) Read(string json) => DevBoxSettings.Read(JsonDocument.Parse(json).RootElement);

        Assert.Equal((false, 15), Of(DevBoxSettings.Read(null).Settings));
        Assert.Equal((true, 5), Of(Read("""{"keepAwake":true,"intervalMinutes":5}""").Item1));
        var (capped, problems) = Read("""{"keepAwake":true,"intervalMinutes":240}""");
        Assert.Equal((true, 30), Of(capped));
        Assert.Contains("more than 30", Assert.Single(problems));
        // Nonsense is the default, said; a keepAwake that is not true or false is off, said.
        Assert.Equal(15, Read("""{"intervalMinutes":"soon"}""").Item1.IntervalMinutes);
        Assert.Equal(15, Read("""{"intervalMinutes":0}""").Item1.IntervalMinutes);
        var (unclear, said) = Read("""{"keepAwake":"yes"}""");
        Assert.False(unclear.KeepAwake);
        Assert.Single(said);
        Assert.False(Read("[]").Item1.KeepAwake);

        static (bool, int) Of(DevBoxSettings s) => (s.KeepAwake, s.IntervalMinutes);
    }

    KeepAwakeService Service(FakeDevCenter dc, IDevCenterToken? token = null, Func<KeepAwakeOwner?>? agentHaBridge = null, TimeProvider? time = null, DevBoxSettings? settings = null, TimeProvider? deadlineTime = null) =>
        new(new KeepAwakeOptions
        {
            Settings = settings ?? new DevBoxSettings { KeepAwake = true },
            FindIdentity = () => (Box, null),
            Token = token ?? new FakeToken(),
            Http = dc,
            Lock = new FileKeepAwakeLock(Path.Combine(root, "devbox-keepawake.lock")),
            AgentHaBridgeKeepAwake = agentHaBridge ?? (() => null),
            Time = time ?? new FakeTimeProvider(Now),
            DeadlineTime = deadlineTime ?? TimeProvider.System,
        }, m => { lock (log) { log.Add(m); } });

    static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) { throw new TimeoutException($"waited for {what}"); }
            await Task.Delay(10);
        }
    }

    sealed class FakeRunner(CommandResult result) : ICommandRunner
    {
        public readonly List<(string Program, IReadOnlyList<string> Arguments)> Runs = [];
        public string Accounts = """[{"id":"fake-sub","tenantId":"fake-tenant"}]""";
        public Func<IReadOnlyList<string>, CommandResult>? Answer;
        public Func<IReadOnlyList<string>, Task<CommandResult>>? AsyncAnswer;
        public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Runs.Add((program, arguments));
            if (AsyncAnswer is not null) { return AsyncAnswer(arguments); }
            if (arguments.Contains("--subscription") && arguments.Contains("--tenant"))
            { return Task.FromResult(new CommandResult(true, false, 1, "Please specify only one of subscription and tenant, not both")); }
            return Task.FromResult(arguments[1] == "list" && result.ExitCode == 0 ? new(true, false, 0, Accounts) : Answer?.Invoke(arguments) ?? result);
        }
    }
}
