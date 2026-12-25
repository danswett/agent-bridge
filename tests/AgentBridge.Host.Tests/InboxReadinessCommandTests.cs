using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Local;
using AgentBridge.Transport;
using Xunit;

// #5943: `agent-bridge-host inbox readiness` says whether this host could turn messageDelivery.mailbox on.
public sealed class InboxReadinessCommandTests
{
    readonly List<string> ops = [];
    readonly List<string> probes = [];

    static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    Func<string, object?, Task<JsonElement>> Host(Func<JsonElement> read) => (op, data) =>
    {
        ops.Add(op);
        if (op == "inbox.read") { probes.Add(Json(data!).GetRawText()); }
        return Task.FromResult(op switch { "host.status" => Json(new { version = "1.2.3+abc" }), "inbox.read" => read(), _ => Json(new { }) });
    };

    Func<string, object?, Task<JsonElement>> Refusing(string reason) => Host(() => Json(new { refused = reason }));

    Task<(int Code, string Output, string Error)> Run(Func<string, object?, Task<JsonElement>> host, string? mailbox, params string[] options) =>
        RunLane(host, mailbox, true, options);

    async Task<(int Code, string Output, string Error)> RunLane(Func<string, object?, Task<JsonElement>> host, string? mailbox, bool laneDelivery, params string[] options)
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        var code = await InboxReadinessCommand.ExecuteAsync(["inbox", "readiness", .. options], output, error, host, mailbox, laneDelivery);
        return (code, output.ToString(), error.ToString());
    }

    [Theory, InlineData("fleet"), InlineData("all")]
    public async Task A_mailbox_setting_on_with_no_route_wired_is_inert(string mailbox)
    {
        var (code, output, _) = await Run(Refusing("unavailable"), mailbox);
        Assert.Equal(InboxReadinessCommand.Exit.Inert, code);
        Assert.Contains("build: 1.2.3+abc", output);
        Assert.Contains($"messageDelivery.mailbox: {mailbox}", output);
        Assert.Contains("mailbox route: not wired", output);
        Assert.Contains("reader ops: not answering", output);
        Assert.Contains("readiness: inert", output);
    }

    [Fact]
    public async Task The_probe_sends_a_request_the_host_must_refuse_so_it_reads_and_commits_nothing()
    {
        await Run(Refusing("request"), "fleet");
        Assert.Equal(["hello", "host.status", "inbox.read"], ops);
        Assert.Equal(["[]"], probes);
    }

    [Fact]
    public async Task A_wired_route_whose_reader_ops_answer_is_ready()
    {
        var (code, output, _) = await Run(Refusing("request"), "fleet");
        Assert.Equal(InboxReadinessCommand.Exit.Ready, code);
        Assert.Contains("mailbox route: wired", output);
        Assert.Contains("reader ops: answering", output);
        Assert.Contains("readiness: ready", output);
    }

    // The host runs the mailbox only for the default profile; a named profile's reader answers but its messages stay typed.
    [Theory, InlineData("fleet"), InlineData("all")]
    public async Task A_named_profile_with_the_mailbox_on_and_a_route_wired_is_inert(string mailbox)
    {
        var (code, output, _) = await Run(Refusing("request"), mailbox, "--profile", "named");
        Assert.Equal(InboxReadinessCommand.Exit.Inert, code);
        Assert.Contains("mailbox route: wired", output);
        Assert.Contains("profile routing: named profile, never mailboxed", output);
        Assert.Contains("readiness: inert", output);
        Assert.Contains("profile routing: default profile", (await Run(Refusing("request"), mailbox)).Output);
        Assert.Equal(InboxReadinessCommand.Exit.Off, (await Run(Refusing("request"), "off", "--profile", "named")).Code);
    }

    [Fact]
    public async Task A_mailbox_setting_off_is_off_whatever_the_route()
    {
        Assert.Equal(InboxReadinessCommand.Exit.Off, (await Run(Refusing("unavailable"), "off")).Code);
        var (code, output, _) = await Run(Refusing("request"), "off");
        Assert.Equal(InboxReadinessCommand.Exit.Off, code);
        Assert.Contains("readiness: off", output);
    }

    [Fact]
    public async Task A_host_too_old_for_the_reader_ops_must_be_updated_first()
    {
        var (code, output, _) = await Run(Host(() => throw new HostErrorException("unknown op inbox.read")), "fleet");
        Assert.Equal(InboxReadinessCommand.Exit.UpdateFirst, code);
        Assert.Contains("reader ops: not in this build", output);
        Assert.Contains("readiness: update-first", output);
    }

    [Fact]
    public async Task A_host_that_cannot_be_reached_or_answers_badly_is_unreadable_and_its_text_is_not_echoed()
    {
        Task<JsonElement> Throws(string op, object? data) => throw new IOException("SECRET-BODY");
        var unreachable = await Run(Throws, "fleet");
        Assert.Equal(InboxReadinessCommand.Exit.Unreadable, unreachable.Code);
        Assert.Contains("readiness: unreadable", unreachable.Output);
        foreach (var reply in new[] { Json(new { text = "SECRET-BODY" }), Json(new { refused = "SECRET-BODY" }), Json("SECRET-BODY") })
        {
            var garbled = await Run(Host(() => reply), "fleet");
            Assert.Equal(InboxReadinessCommand.Exit.Unreadable, garbled.Code);
            Assert.DoesNotContain("SECRET-BODY", garbled.Output + garbled.Error);
        }
        Assert.DoesNotContain("SECRET-BODY", unreachable.Output + unreachable.Error);
        var other = await Run(Host(() => throw new HostErrorException("refused: SECRET-BODY")), "fleet");
        Assert.Equal(InboxReadinessCommand.Exit.Unreadable, other.Code);
        Assert.DoesNotContain("SECRET-BODY", other.Output + other.Error);
    }

    [Fact]
    public async Task A_config_that_cannot_be_read_is_unreadable()
    {
        var (code, output, _) = await Run(Refusing("request"), null);
        Assert.Equal(InboxReadinessCommand.Exit.Unreadable, code);
        Assert.Contains("messageDelivery.mailbox: unreadable", output);
    }

    [Fact]
    public async Task A_host_status_it_cannot_give_leaves_the_build_and_read_only_unknown_so_the_host_is_not_ready()
    {
        var host = Refusing("request");
        Func<string, object?, Task<JsonElement>> noStatus = (op, data) => op == "host.status" ? throw new HostErrorException("refused") : host(op, data);
        var (code, output, _) = await Run(noStatus, "fleet");
        Assert.Equal(InboxReadinessCommand.Exit.Unreadable, code);
        Assert.Contains("build: unknown", output);
        Assert.Contains("mailbox route: wired", output);
        Assert.Contains("read-only: unknown", output);
    }

    // #9944: a read-only host (delivery.readOnly or G5) or one with lane delivery off mailboxes nothing, though its reader ops answer.
    [Fact]
    public async Task A_read_only_host_with_a_route_wired_is_inert_and_its_reason_is_not_echoed()
    {
        var host = Refusing("request");
        Func<string, object?, Task<JsonElement>> readOnly = (op, data) => op == "host.status" ? Task.FromResult(Json(new { version = "1.2.3", readOnly = "SECRET-BODY" })) : host(op, data);
        var (code, output, error) = await Run(readOnly, "fleet");
        Assert.Equal(InboxReadinessCommand.Exit.Inert, code);
        Assert.Contains("read-only: yes", output);
        Assert.Contains("readiness: inert", output);
        Assert.DoesNotContain("SECRET-BODY", output + error);
        var off = await Run(readOnly, "off");
        Assert.Equal(InboxReadinessCommand.Exit.Off, off.Code);
        Assert.DoesNotContain("would deliver", off.Output);
        Assert.Contains("read-only: no", (await Run(host, "fleet")).Output);
    }

    [Fact]
    public async Task Lane_delivery_off_with_a_route_wired_is_inert()
    {
        var (code, output, _) = await RunLane(Refusing("request"), "fleet", false);
        Assert.Equal(InboxReadinessCommand.Exit.Inert, code);
        Assert.Contains("agentMessaging.laneDelivery: off", output);
        Assert.Contains("readiness: inert", output);
        Assert.DoesNotContain("would deliver", (await RunLane(Refusing("request"), "off", false)).Output);
        Assert.Contains("agentMessaging.laneDelivery: on", (await Run(Refusing("request"), "fleet")).Output);
    }

    [Fact]
    public async Task A_named_profile_with_the_mailbox_off_is_not_told_that_turning_it_on_would_deliver()
    {
        var (code, output, _) = await Run(Refusing("request"), "off", "--profile", "named");
        Assert.Equal(InboxReadinessCommand.Exit.Off, code);
        Assert.DoesNotContain("would deliver", output);
        Assert.Contains("only the default profile is mailboxed", output);
        Assert.Contains("would deliver", (await Run(Refusing("request"), "off")).Output);
    }

    [Fact]
    public async Task Proven_readers_are_not_claimed_to_have_no_source()
    {
        var (_, output, _) = await Run(Refusing("request"), "fleet");
        Assert.DoesNotContain("no reader advert source", output);
        Assert.Contains("proven readers: not checked", output);
    }

    [Theory]
    [InlineData("SECRET-BODY")]
    [InlineData("1.2.3\n")]
    [InlineData("1.2.3\nSECRET")]
    [InlineData("v1.2.3")]
    [InlineData("1")]
    [InlineData("1..2")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3+")]
    [InlineData("1.2.3-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task A_host_status_version_that_is_not_a_dotted_numeric_version_prints_as_unknown(string version)
    {
        var host = Refusing("request");
        Func<string, object?, Task<JsonElement>> odd = (op, data) => op == "host.status" ? Task.FromResult(Json(new { version })) : host(op, data);
        var (_, output, _) = await Run(odd, "fleet");
        Assert.Contains("build: unknown", output);
        Assert.DoesNotContain("SECRET", output);
    }

    [Theory, InlineData("0.1.6175"), InlineData("1.2.3-preview.4"), InlineData("1.2.3.4+abc.5")]
    public async Task A_host_status_version_with_optional_prerelease_and_build_metadata_is_printed(string version)
    {
        var host = Refusing("request");
        Func<string, object?, Task<JsonElement>> versioned = (op, data) => op == "host.status" ? Task.FromResult(Json(new { version })) : host(op, data);
        var (_, output, _) = await Run(versioned, "fleet");
        Assert.Contains($"build: {version}{Environment.NewLine}", output);
    }

    [Theory]
    [InlineData("--json")]
    [InlineData("--profile")]
    [InlineData("--profile", "bad/name")]
    [InlineData("--profile", "a", "--profile", "a")]
    public async Task A_bad_command_line_is_a_usage_error_and_reaches_no_host(params string[] options)
    {
        var (code, _, error) = await Run(Refusing("request"), "fleet", options);
        Assert.Equal(InboxReadinessCommand.Exit.Usage, code);
        Assert.Empty(ops);
        Assert.StartsWith("usage: ", error);
    }

    [Fact]
    public async Task A_host_with_no_pipe_is_unreadable_and_reads_the_profile_config()
    {
        var root = Path.Combine(Path.GetTempPath(), "ab-readiness-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "default"));
        try
        {
            File.WriteAllText(Path.Combine(root, "default", "config.json"), """{"messageDelivery":{"mailbox":"fleet"}}""");
            using var output = new StringWriter(); using var error = new StringWriter();
            var code = await InboxReadinessCommand.RunAsync(["inbox", "readiness"], root, output, error, _ => throw new IOException("SECRET-BODY"));
            Assert.Equal(InboxReadinessCommand.Exit.Unreadable, code);
            Assert.Contains("messageDelivery.mailbox: fleet", output.ToString());
            Assert.DoesNotContain("SECRET-BODY", output.ToString() + error);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
