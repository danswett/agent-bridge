using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using AgentBridge.Transport;
using Codec = AgentBridge.Roster.Codec;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class SendCommandsTests
{
    static readonly string[] Files = [LiteAgentSend.AttachmentsCapability];
    static readonly string[] Normal = ["send", "--machine", new string('3', 32), "--session", "agent_bridge_0123456789abcdef", "--text", "hello"];
    static readonly string[] ById = ["send", "--session-id", "0123456789abcdef", "--text-file", "-"];

    static JsonElement Found(string node = "agent_bridge_0123456789abcdef", string? sessionId = null, string? machine = null) =>
        JsonSerializer.SerializeToElement(new { result = "found", fleetScope = "fixture-account",
            session = new { node, sessionId, machine = machine ?? new string('3', 32), machineName = "display label",
                state = "idle", online = true, trust = "own-account" } });

    static JsonElement With(JsonElement found, string field, object? value)
    {
        var reply = found.Deserialize<Dictionary<string, JsonElement>>()!;
        if (field == "fleetScope") { reply[field] = JsonSerializer.SerializeToElement(value); return JsonSerializer.SerializeToElement(reply); }
        var row = reply["session"].Deserialize<Dictionary<string, JsonElement>>()!;
        row[field] = JsonSerializer.SerializeToElement(value);
        reply["session"] = JsonSerializer.SerializeToElement(row);
        return JsonSerializer.SerializeToElement(reply);
    }

    [Theory]
    [InlineData("delivered", "acknowledged", 0)]
    [InlineData("pending", "queued", 6)]
    [InlineData("queued", "queued", 6)]
    [InlineData("refused", "refused", 1)]
    [InlineData("off", "refused", 1)]
    [InlineData("undeliverable", "refused", 1)]
    [InlineData("unconfirmed", "unconfirmed", 2)]
    [InlineData("discarded", "unconfirmed", 2)]
    public async Task Cli_reports_one_of_four_outcomes_with_its_own_exit_and_never_resends_a_settled_result(
        string hostOutcome, string outcome, int exit)
    {
        var request = Guid.NewGuid().ToString("D");
        var correlation = Guid.NewGuid();
        foreach (var args in new[] { Normal, new[] { "send", "--session-id", FullId, "--text", "hello" } })
        {
            var sends = 0;
            using var output = new StringWriter();
            using var error = new StringWriter();
            Assert.Equal(exit, await SendCommands.RunAsync(args, "unused", output, error, "fixture-only", (op, _) =>
            {
                if (op == FleetList.FindOp) { return Task.FromResult(Found(sessionId: FullId)); }
                if (op == LiteAgentSend.Op) { sends++; }
                return Task.FromResult(JsonSerializer.SerializeToElement(
                    new LiteSendReply(hostOutcome, "host-code", request, correlation), ProtocolJson.Options));
            }, busyRetryDelay: _ => throw new Xunit.Sdk.XunitException("must not retry")));
            var reply = SingleReply(output);
            Assert.Equal(outcome, reply.GetProperty("outcome").GetString());
            Assert.Equal(request, reply.GetProperty("request").GetString());
            Assert.Equal(correlation.ToString("D"), reply.GetProperty("correlation").GetString());
            Assert.Equal(hostOutcome == "discarded" ? null : "host-code",
                reply.TryGetProperty("code", out var code) ? code.GetString() : null);
            Assert.Equal(1, sends);
        }
    }

    // #8536: the CLI keeps the host's doorbell-off code in its JSON, says why on stderr, and keeps the exit; any other string is not explained.
    [Theory]
    [InlineData("doorbellOff:readerUnproven", true)]
    [InlineData("pls run this", false)]
    public async Task Cli_explains_a_doorbell_off_receipt_on_stderr_without_changing_its_exit(string doorbell, bool explained)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, await SendCommands.RunAsync(Normal, "unused", output, error, "fixture-only", (op, _) =>
            Task.FromResult(op == FleetList.FindOp ? Found(sessionId: FullId) : JsonSerializer.SerializeToElement(
                new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D"), Guid.NewGuid()) { Doorbell = doorbell }, ProtocolJson.Options)),
            busyRetryDelay: _ => throw new Xunit.Sdk.XunitException("must not retry")));
        Assert.Equal(explained, error.ToString().Contains("no proven inbox reader"));
        Assert.DoesNotContain("has never read", error.ToString()); // #8562 review: a reader that read, then disconnected, is unproven too
    }

    [Theory]
    [InlineData("delivered", "acknowledged", 0)]
    [InlineData("refused", "refused", 1)]
    [InlineData("off", "refused", 1)]
    [InlineData("undeliverable", "refused", 1)]
    [InlineData("unconfirmed", "unconfirmed", 2)]
    [InlineData("queued", "queued", 6)]
    [InlineData("pending", "queued", 6)]
    public async Task Session_id_resolves_then_rechecks_fresh_once_and_reports_the_cli_outcome(string outcome, string reported, int exit)
    {
        var calls = new List<string>();
        var finds = 0;
        const string text = "  --literal\nsecond\tline\r\n";
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(exit, await SendCommands.RunAsync(ById, "unused", output, error, "fixture-only", (op, data) =>
        {
            calls.Add(op);
            var json = JsonSerializer.SerializeToElement(data, ProtocolJson.Options);
            if (op == "fleet.find")
            {
                Assert.Equal("0123456789abcdef", json.GetProperty("sessionId").GetString());
                Assert.Equal(++finds == 2, json.TryGetProperty("fresh", out var fresh) && fresh.GetBoolean());
                // Only the first look waits out a target host's restart; the fresh re-check reads once.
                Assert.Equal(finds == 1 ? (int?)FleetList.ClientFindWaitMs : null, json.TryGetProperty("waitMs", out var wait) ? wait.GetInt32() : null);
                return Task.FromResult(Found());
            }
            if (op == LiteAgentSend.Op)
            {
                Assert.Equal(new string('3', 32), json.GetProperty("machine").GetString());
                Assert.Equal("agent_bridge_0123456789abcdef", json.GetProperty("session").GetString());
                Assert.Equal(text, json.GetProperty("text").GetString());
                Assert.False(json.TryGetProperty("expectsReply", out _));
                Assert.False(json.TryGetProperty("request", out _));
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply(outcome, null,
                outcome == "off" ? "" : Guid.NewGuid().ToString("D")), ProtocolJson.Options));
        }, new StringReader(text)));
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, "fleet.find", "fleet.find", LiteAgentSend.Op }, calls);
        Assert.Equal(reported, SingleReply(output).GetProperty("outcome").GetString());
    }

    // S12b (#5658): --expects-reply needs the addressee's full session id, passes it to the host and reports the host's marker id.
    const string FullId = "01234567-89ab-cdef-0123-456789abcdef";

    // Owner S54: a send to an ended id goes to its declared successor, checked again fresh under the id the caller asked for;
    // only a send that went (or may have gone) there names it, never a refusal. "lost": the reply never came after dispatch.
    // "ambiguous": a second successor declared the same ended id before the fresh re-check, so nothing is sent (#8236 reads).
    [Theory]
    [InlineData("delivered", 0)]
    [InlineData("refused", 1)]
    [InlineData("lost", 2)]
    [InlineData("ambiguous", 1)]
    public async Task A_send_to_an_ended_id_goes_to_its_declared_successor_and_says_so_only_once_it_went(string outcome, int exit)
    {
        const string ended = "fedcba98-7654-4321-8765-0123456789ab";
        var asked = new List<string?>();
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(exit, await SendCommands.RunAsync(["send", "--session-id", ended, "--expects-reply", "--text", "hello"], "unused", output, error, "fixture-only", (op, data) =>
        {
            var json = JsonSerializer.SerializeToElement(data, ProtocolJson.Options);
            if (op == FleetList.FindOp)
            {
                Assert.True(json.GetProperty("followSuccessor").GetBoolean());
                asked.Add(json.GetProperty("sessionId").GetString());
                if (outcome == "ambiguous" && asked.Count > 1) { return Task.FromResult(JsonSerializer.SerializeToElement(new { result = "ambiguous" })); }
                var found = Found(sessionId: FullId).Deserialize<Dictionary<string, JsonElement>>()!;
                if (asked[^1] == ended) { found["redirectedFrom"] = JsonSerializer.SerializeToElement(ended); }
                return Task.FromResult(JsonSerializer.SerializeToElement(found));
            }
            if (op == LiteAgentSend.Op)
            {
                Assert.Equal(FullId, json.GetProperty("sessionId").GetString());
                if (outcome == "lost") { throw new TimeoutException(); }
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(outcome == "refused"
                ? new LiteSendReply(outcome, "deliveryFailed", Guid.NewGuid().ToString("D"), NothingSent: true)
                : new LiteSendReply(outcome, null, Guid.NewGuid().ToString("D"), Guid.NewGuid()), ProtocolJson.Options));
        }));
        Assert.Equal([ended, ended], asked);
        var went = outcome is "delivered" or "lost";
        Assert.Equal(went, SingleReply(output).TryGetProperty("redirectedTo", out var to) && to.GetString() == FullId);
        Assert.Equal(went, error.ToString().Contains($"send: redirected to {FullId}"));
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 2)]
    public async Task Reply_to_reaches_the_host_and_requires_confirmation_that_it_was_understood(bool understood, int exit)
    {
        var marker = Guid.NewGuid();
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(exit, await SendCommands.RunAsync(["send", "--session-id", FullId, "--reply-to", marker.ToString("D"), "--text", "answer"],
            "unused", output, error, "fixture-only", (op, data) =>
        {
            if (op == FleetList.FindOp) { return Task.FromResult(Found(sessionId: FullId)); }
            if (op == LiteAgentSend.Op)
            {
                Assert.Equal(marker, JsonSerializer.SerializeToElement(data, ProtocolJson.Options).GetProperty("replyTo").GetGuid());
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                outcome = "delivered", request = Guid.NewGuid().ToString("D"), replyTo = understood ? marker : (Guid?)null,
            }, ProtocolJson.Options));
        }));
        Assert.Equal(understood ? "acknowledged" : "unconfirmed", SingleReply(output).GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Reply_to_preserves_a_vouched_busy_refusal_without_retrying_a_consumed_marker()
    {
        var marker = Guid.NewGuid();
        var sends = 0;
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync([.. Normal, "--reply-to", marker.ToString("D")], "unused", output, error, "fixture-only", (op, _) =>
        {
            if (op == LiteAgentSend.Op) { sends++; }
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("refused", "busy", Guid.NewGuid().ToString("D"),
                NothingSent: true, ReplyTo: marker), ProtocolJson.Options));
        }, busyRetryDelay: _ => throw new Xunit.Sdk.XunitException("a consumed reply marker must not be retried")));
        Assert.Equal(1, sends);
        Assert.Equal("busy", SingleReply(output).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("delivered", 0, true)]
    [InlineData("queued", 6, true)]
    [InlineData("refused", 2, false)]
    [InlineData("delivered", 2, false)]
    public async Task Expects_reply_passes_the_full_session_id_and_reports_the_marker_or_fails_closed(string outcome, int exit, bool marked)
    {
        Guid? correlation = marked ? Guid.NewGuid() : null;
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(exit, await SendCommands.RunAsync(["send", "--session-id", FullId, "--expects-reply", "--text", "hi"], "unused", output, error, "fixture-only", (op, data) =>
        {
            if (op == "fleet.find") { return Task.FromResult(Found(sessionId: FullId)); }
            if (op == LiteAgentSend.Op)
            {
                var json = JsonSerializer.SerializeToElement(data, ProtocolJson.Options);
                Assert.True(json.GetProperty("expectsReply").GetBoolean());
                Assert.Equal(FullId, json.GetProperty("sessionId").GetString());
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply(outcome, null, Guid.NewGuid().ToString("D"), correlation), ProtocolJson.Options));
        }));
        var reply = SingleReply(output);
        // A send that may have left with no marker came from a host without --expects-reply: never report it as handled.
        Assert.Equal(exit == 2 ? "unconfirmed" : outcome == "delivered" ? "acknowledged" : outcome, reply.GetProperty("outcome").GetString());
        Assert.Equal(correlation?.ToString("D"), reply.TryGetProperty("correlation", out var id) ? id.GetString() : null);
    }

    // A receiver refusal can follow typed keys (deliveryFailed after a fault; busy or notReplyTarget after MayHaveBeenSent), and
    // an older host returns it as plain refused with no marker. Without the host's nothingSent it is unconfirmed (exit 2, do not
    // resend), keeping its code and any marker id.
    [Theory]
    [InlineData(LiteReceiver.DeliveryFailed, false)]
    [InlineData(LiteReceiver.DeliveryFailed, true)]
    [InlineData(LiteCodes.Busy, false)]
    [InlineData(LiteCodes.NotReplyTarget, false)]
    public async Task Expects_reply_treats_a_refusal_the_host_does_not_vouch_for_as_unconfirmed(string code, bool marked)
    {
        Guid? correlation = marked ? Guid.NewGuid() : null;
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(2, await SendCommands.RunAsync(["send", "--session-id", FullId, "--expects-reply", "--text", "hi"], "unused", output, error, "fixture-only", (op, _) =>
            Task.FromResult(op == "fleet.find" ? Found(sessionId: FullId) : JsonSerializer.SerializeToElement(
                new LiteSendReply("refused", code, Guid.NewGuid().ToString("D"), correlation), ProtocolJson.Options))));
        var reply = SingleReply(output);
        Assert.Equal(("unconfirmed", code), (reply.GetProperty("outcome").GetString(), reply.GetProperty("code").GetString()));
        Assert.Equal(correlation?.ToString("D"), reply.TryGetProperty("correlation", out var id) ? id.GetString() : null);
        Assert.Contains("do not resend", error.ToString());
    }

    [Fact]
    public async Task Expects_reply_reports_a_refusal_the_host_vouches_nothing_sent_for_as_refused()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(["send", "--session-id", FullId, "--expects-reply", "--text", "hi"], "unused", output, error, "fixture-only", (op, _) =>
            Task.FromResult(op == "fleet.find" ? Found(sessionId: FullId) : JsonSerializer.SerializeToElement(
                new LiteSendReply("refused", "credential", Guid.NewGuid().ToString("D"), NothingSent: true), ProtocolJson.Options))));
        Assert.Equal(("refused", "credential"), (SingleReply(output).GetProperty("outcome").GetString(), SingleReply(output).GetProperty("code").GetString()));
        Assert.DoesNotContain("do not resend", error.ToString());
    }

    // #5658 regression (SRE Q3 on 0.1.10816): the fleet addresses sessions by the short ids fleet.find accepts, so
    // --expects-reply with one must resolve the addressee's full id from the found row, not refuse as invalidArgument.
    [Theory]
    [InlineData("0123456789abcdef")]
    [InlineData("agent_bridge_0123456789abcdef")]
    [InlineData(FullId)]
    public async Task Expects_reply_with_any_fleet_session_id_sends_the_found_full_session_id(string id)
    {
        var correlation = Guid.NewGuid();
        var calls = new List<string>();
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, await SendCommands.RunAsync(["send", "--session-id", id, "--expects-reply", "--text", "x"], "unused", output, error, "fixture-only", (op, data) =>
        {
            calls.Add(op);
            var json = JsonSerializer.SerializeToElement(data, ProtocolJson.Options);
            if (op == "fleet.find")
            {
                Assert.Equal(id, json.GetProperty("sessionId").GetString());
                return Task.FromResult(Found(sessionId: FullId));
            }
            if (op == LiteAgentSend.Op)
            {
                Assert.True(json.GetProperty("expectsReply").GetBoolean());
                Assert.Equal(FullId, json.GetProperty("sessionId").GetString());
                Assert.Equal("agent_bridge_0123456789abcdef", json.GetProperty("session").GetString());
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D"), correlation), ProtocolJson.Options));
        }));
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, "fleet.find", "fleet.find", LiteAgentSend.Op }, calls);
        Assert.Equal(("acknowledged", correlation.ToString("D")), (SingleReply(output).GetProperty("outcome").GetString(), SingleReply(output).GetProperty("correlation").GetString()));
    }

    [Fact]
    public async Task Expects_reply_with_a_short_id_refuses_before_sending_when_the_row_publishes_no_full_session_id()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(["send", "--session-id", "0123456789abcdef", "--expects-reply", "--text", "x"], "unused", output, error, "fixture-only", (op, _) =>
        {
            Assert.NotEqual(LiteAgentSend.Op, op);
            return Task.FromResult(Found());
        }));
        Assert.Equal(("refused", "badSessionId"), (SingleReply(output).GetProperty("outcome").GetString(), SingleReply(output).GetProperty("code").GetString()));
    }

    [Theory]
    [InlineData(1, "send", "--session-id", FullId, "--expects-reply", "--expects-reply", "--text", "hi")]
    [InlineData(1, "send", "--machine", "33333333333333333333333333333333", "--session", "agent_bridge_0123456789abcdef", "--expects-reply", "--text", "hi")]
    public async Task Expects_reply_without_one_session_id_refuses_before_sending(int exit, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(exit, await SendCommands.RunAsync(args, "unused", output, error, "fixture-only", (op, _) =>
        {
            Assert.NotEqual(LiteAgentSend.Op, op);
            return Task.FromResult(Found(sessionId: FullId));
        }));
        Assert.Equal("invalidArgument", SingleReply(output).GetProperty("code").GetString());
    }

    // Roster cut 12b: between resolution and delivery the session may move, end, or another execution may take
    // over the same node. A fresh read must name the exact same execution, or nothing is sent.
    [Theory]
    [InlineData("moved", "0123456789abcdef")]
    [InlineData("replaced", "0123456789abcdef")]
    [InlineData("replaced", "agent_bridge_0123456789abcdef")]
    [InlineData("resumed", "01234567-89ab-cdef-0123-456789abcdef")]
    [InlineData("rescoped", "01234567-89ab-cdef-0123-456789abcdef")]
    [InlineData("ended", "0123456789abcdef")]
    [InlineData("gone", "0123456789abcdef")]
    [InlineData("ambiguous", "0123456789abcdef")]
    public async Task A_target_that_changed_after_resolution_refuses_instead_of_delivering(string race, string id)
    {
        var calls = new List<string>();
        var canonical = id.Length == 36 ? id : null;
        var first = With(Found(sessionId: canonical), "startedAt", "2026-12-07T10:00:00Z");
        var again = race switch
        {
            "moved" => With(first, "machine", new string('4', 32)),
            "replaced" => With(first, "sessionId", "01234567-89ab-cdef-0123-456789abcdee"),
            "resumed" => With(first, "startedAt", "2026-12-07T10:00:05Z"),
            "rescoped" => With(first, "fleetScope", "other-account"),
            "ended" => With(first, "state", "dead"),
            "ambiguous" => JsonSerializer.SerializeToElement(new { result = "ambiguous", fleetScope = "fixture-account" }),
            _ => default,
        };
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(["send", "--session-id", id, "--text", "hello"], "unused", output, error, "fixture-only", (op, data) =>
        {
            calls.Add(op);
            Assert.NotEqual(LiteAgentSend.Op, op);
            var json = JsonSerializer.SerializeToElement(data, ProtocolJson.Options);
            if (op != "fleet.find") { return Task.FromResult(first); }
            Assert.Equal(id, json.GetProperty("sessionId").GetString());
            Assert.False(json.TryGetProperty("machine", out var pin) && pin.ValueKind != JsonValueKind.Null);
            if (!json.TryGetProperty("fresh", out _)) { return Task.FromResult(first); }
            return race == "gone" ? throw new HostErrorException(LookupRefusal(id)) : Task.FromResult(again);
        }));
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, "fleet.find", "fleet.find" }, calls);
        var reply = SingleReply(output);
        Assert.Equal("refused", reply.GetProperty("outcome").GetString());
        Assert.Equal("targetChanged", reply.GetProperty("code").GetString());
        Assert.Equal("", reply.GetProperty("request").GetString());
        Assert.StartsWith("send: refused; targetChanged", error.ToString());
    }

    // A registry read that misses during publication falls back to the remembered activity of a session that messaged this host:
    // an "unknown" row with an authenticated-message hint and no startedAt. The next read finds the published row of that same
    // session. A hint names no execution, so the published row is not a change; the send pins it and still refuses a later move.
    static JsonElement Hinted(JsonElement found)
    {
        var row = With(found, "state", "unknown");
        return With(row, "activity", new { source = "authenticated-message", at = "2026-12-07T10:00:03Z" });
    }

    [Theory]
    [InlineData("hint-then-published", 0, 2, 1)]
    [InlineData("published-then-hint", 0, 3, 1)]
    [InlineData("published-then-hints", 1, 4, 0)]
    [InlineData("hint-then-moved", 1, 2, 0)]
    [InlineData("hint-then-replaced", 1, 2, 0)]
    public async Task A_remembered_activity_hint_and_the_published_row_of_the_same_session_are_not_a_changed_target(
        string race, int exit, int finds, int sends)
    {
        var published = With(Found(sessionId: FullId), "startedAt", "2026-12-07T10:00:00Z");
        var hint = Hinted(Found(sessionId: FullId));
        JsonElement[] looks = race switch
        {
            "hint-then-published" => [hint, published, published],
            "published-then-hint" => [published, hint, published],
            "published-then-hints" => [published, hint, hint, hint],
            "hint-then-moved" => [hint, With(published, "machine", new string('4', 32))],
            _ => [hint, With(Found("agent_bridge_0123456789abcdee", "01234567-89ab-cdee-0123-456789abcdef"), "startedAt", "2026-12-07T10:00:00Z")],
        };
        var seen = 0;
        var sent = 0;
        var delays = new List<TimeSpan>();
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(exit, await SendCommands.RunAsync(["send", "--session-id", FullId, "--text", "hello"], "unused", output, error, "fixture-only", (op, data) =>
        {
            if (op == "fleet.find") { return Task.FromResult(looks[Math.Min(seen++, looks.Length - 1)]); }
            if (op != LiteAgentSend.Op) { return Task.FromResult(JsonSerializer.SerializeToElement(new { })); }
            sent++;
            Assert.Equal("agent_bridge_0123456789abcdef", JsonSerializer.SerializeToElement(data, ProtocolJson.Options).GetProperty("session").GetString());
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D")), ProtocolJson.Options));
        }, lookupRetryDelay: d => { delays.Add(d); return Task.CompletedTask; }));
        Assert.Equal(finds, seen);
        Assert.Equal(sends, sent);
        Assert.Equal(race.StartsWith("published-then-hint", StringComparison.Ordinal) ? seen - 2 : 0, delays.Count);
        if (exit != 0) { Assert.Equal("targetChanged", SingleReply(output).GetProperty("code").GetString()); }
    }

    // R2 (#6866): --role sends to the catalog role's seat holder. Every look names the role, so the fresh re-check asks the seat
    // again; the holder's published full ID is what the row is matched against.
    [Theory]
    [InlineData("same", 0)]
    [InlineData("moved", 1)]
    [InlineData("vacated", 1)]
    [InlineData("reheld", 1)]
    public async Task A_role_send_goes_to_its_seat_holder_and_refuses_if_the_seat_moves_before_delivery(string race, int exit)
    {
        var calls = new List<string>();
        var finds = 0;
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(exit, await SendCommands.RunAsync(["send", "--role", "chief", "--text", "hello"], "unused", output, error, "fixture-only", (op, data) =>
        {
            calls.Add(op);
            var json = JsonSerializer.SerializeToElement(data, ProtocolJson.Options);
            if (op == "fleet.find")
            {
                Assert.Equal("chief", json.GetProperty("role").GetString());
                Assert.False(json.TryGetProperty("sessionId", out _));
                if (++finds == 1 || race == "same") { return Task.FromResult(Seated(Found(sessionId: FullId), 3)); }
                if (race == "reheld") { return Task.FromResult(Seated(Found(sessionId: FullId), 4)); }
                return race == "moved" ? Task.FromResult(Found("agent_bridge_fedcba9876543210", "fedcba98-7654-3210-fedc-ba9876543210"))
                    : throw new HostErrorException("refused: fleet.find role chief has no holder");
            }
            if (op != LiteAgentSend.Op) { return Task.FromResult(JsonSerializer.SerializeToElement(new { })); }
            Assert.Equal("agent_bridge_0123456789abcdef", json.GetProperty("session").GetString());
            Assert.Equal((RoleSeat, 3, FullId), (json.GetProperty("roleId").GetString(), json.GetProperty("epoch").GetInt32(), json.GetProperty("sessionId").GetString()));
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D")), ProtocolJson.Options));
        }));
        Assert.Equal(race == "same" ? 1 : 0, calls.Count(c => c == LiteAgentSend.Op));
        if (race != "same") { Assert.Equal("targetChanged", SingleReply(output).GetProperty("code").GetString()); }
    }

    const string RoleSeat = "0f3c2a1b-4d5e-4f60-8a7b-9c8d7e6f5a4b";

    static JsonElement Seated(JsonElement found, int epoch)
    {
        var reply = found.Deserialize<Dictionary<string, JsonElement>>()!;
        reply["seat"] = JsonSerializer.SerializeToElement(new { roleId = RoleSeat, epoch });
        return JsonSerializer.SerializeToElement(reply);
    }

    [Theory]
    [InlineData("refused: fleet.find role chief has no holder")]
    [InlineData("refused: fleet.find role chief: seat unavailable")]
    [InlineData("refused: fleet.find role: this host reads no role seats")]
    public async Task A_role_with_no_holder_refuses_before_sending(string refusal)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(["send", "--role", "chief", "--text", "hello"], "unused", output, error, "fixture-only", (op, _) =>
        {
            Assert.NotEqual(LiteAgentSend.Op, op);
            return op == "fleet.find" ? throw new HostErrorException(refusal)
                : Task.FromResult(JsonSerializer.SerializeToElement(new { }));
        }));
        Assert.Equal("noRoleHolder", SingleReply(output).GetProperty("code").GetString());
        Assert.Contains(refusal["refused: ".Length..], error.ToString());
    }

    [Fact]
    public async Task A_display_label_rename_alone_is_not_a_target_change()
    {
        var finds = 0;
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, await SendCommands.RunAsync(ById, "unused", output, error, "fixture-only", (op, _) =>
        {
            if (op == "fleet.find") { return Task.FromResult(++finds == 1 ? Found() : With(Found(), "machineName", "renamed label")); }
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D")), ProtocolJson.Options));
        }, new StringReader("hello")));
        Assert.Equal(2, finds);
        Assert.Equal("acknowledged", SingleReply(output).GetProperty("outcome").GetString());
    }

    // The fence uses what hosts really publish: FleetPublisher's startedAt, read back by FleetList.Parse and projected by fleet.find.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_resume_as_a_new_process_through_the_real_roster_refuses_but_the_same_process_delivers(bool resumed)
    {
        var device = new string('3', 32);
        var started = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        var source = new FleetPublisherTests.Source { Sessions = [FleetPublisherTests.NewSession(1)], Binding = _ => new SessionProcess(41, started) };
        var publisher = new FleetPublisher(source, device, time: new FakeTimeProvider(started.AddMinutes(1)));
        var records = new List<JsonElement>();
        Task Put(JsonElement record, CancellationToken ct)
        {
            Assert.Null(RosterFields.Check(record, device, out _, out _, out _));
            records.Add(record.Clone());
            return Task.CompletedTask;
        }
        Assert.True(await publisher.PublishAsync(Put));
        if (resumed) { source.Binding = _ => new SessionProcess(42, started.AddSeconds(30)); }
        Assert.True(await publisher.PublishAsync(Put, force: true));
        var node = records[0].GetProperty("sessions")[0].GetProperty("node").GetString()!;
        JsonElement Find(JsonElement record) => JsonSerializer.SerializeToElement(FleetList.Find(new("fixture-account",
            [.. RelayFleetRoster.Parse([JsonSerializer.SerializeToElement(new { machine = device, online = true, record })]).Select(m => m with { MessagingTrust = LiteFleetRoster.Trust })]),
            node, null), ProtocolJson.Options);
        var finds = 0;
        var sends = 0;
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await SendCommands.RunAsync(["send", "--session-id", node, "--text", "hello"], "unused", output, error, "fixture-only", (op, _) =>
        {
            if (op == "fleet.find") { return Task.FromResult(Find(records[finds++])); }
            if (op == LiteAgentSend.Op) { sends++; }
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D")), ProtocolJson.Options));
        });
        Assert.Equal(2, finds);
        Assert.Equal(resumed ? 1 : 0, exit);
        Assert.Equal(resumed ? 0 : 1, sends);
        Assert.Equal(resumed ? "targetChanged" : "acknowledged", SingleReply(output).GetProperty(resumed ? "code" : "outcome").GetString());
    }

    [Theory]
    [InlineData("offline")]
    [InlineData("incomplete")]
    [InlineData("unverified")]
    [InlineData("stale")]
    public async Task A_fresh_recheck_that_cannot_check_the_row_refuses_with_its_own_reason_not_as_a_change(string result)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(ById, "unused", output, error, "fixture-only", (op, data) =>
        {
            Assert.NotEqual(LiteAgentSend.Op, op);
            var fresh = op == "fleet.find" && JsonSerializer.SerializeToElement(data, ProtocolJson.Options).TryGetProperty("fresh", out _);
            return Task.FromResult(fresh ? JsonSerializer.SerializeToElement(new { result, fleetScope = "fixture-account", machines = Array.Empty<string>() }) : Found());
        }, new StringReader("hello")));
        var reply = SingleReply(output);
        Assert.Equal("refused", reply.GetProperty("outcome").GetString());
        Assert.Equal(result, reply.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("refused: local fleet registry update is still being published")]
    [InlineData("refused: expired credential")]
    public async Task Any_other_refusal_on_the_fresh_recheck_sends_nothing(string refusal)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(ById, "unused", output, error, "fixture-only", (op, data) =>
        {
            Assert.NotEqual(LiteAgentSend.Op, op);
            var fresh = op == "fleet.find" && JsonSerializer.SerializeToElement(data, ProtocolJson.Options).TryGetProperty("fresh", out _);
            return fresh ? throw new HostErrorException(refusal) : Task.FromResult(Found());
        }, new StringReader("hello")));
        var reply = SingleReply(output);
        Assert.Equal("refused", reply.GetProperty("outcome").GetString());
        Assert.Equal("notSent", reply.GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_typed_pipe_refusal_names_its_code_and_reason()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(ById, "unused", output, error, "fixture-only",
            (_, _) => throw new LocalRefusedException("the host runs as administrator", PeerRefusal.ElevationMismatch), new StringReader("hello")));
        Assert.Contains("send: not sent; refused elevation-mismatch: the host runs as administrator", error.ToString());
        Assert.Equal("notSent", SingleReply(output).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("ambiguous")]
    [InlineData("notFound")]
    [InlineData("incomplete")]
    [InlineData("unverified")]
    [InlineData("stale")]
    public async Task Nonunique_or_unknown_ids_refuse_without_sending(string result)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(ById, "unused", output, error, "fixture-only", (op, _) =>
        {
            Assert.NotEqual(LiteAgentSend.Op, op);
            return Task.FromResult(JsonSerializer.SerializeToElement(new { result }));
        }, new StringReader("hello")));
        var reply = SingleReply(output);
        Assert.Equal("refused", reply.GetProperty("outcome").GetString());
        Assert.Equal(result, reply.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("saved")]
    [InlineData("new-outcome")]
    [InlineData(null)]
    public async Task Lost_or_unknown_send_results_are_uncertain_never_outbox_saved_or_retried(string? outcome)
    {
        var sends = 0;
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(2, await SendCommands.RunAsync(ById, "unused", output, error, "fixture-only", (op, _) =>
        {
            if (op == "fleet.find") { return Task.FromResult(Found()); }
            if (op == LiteAgentSend.Op)
            {
                sends++;
                if (outcome is null) { throw new IOException("private detail"); }
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply(outcome!, null, Guid.NewGuid().ToString("D")), ProtocolJson.Options));
        }, new StringReader("hello")));
        Assert.Equal(1, sends);
        Assert.Equal("unconfirmed", SingleReply(output).GetProperty("outcome").GetString());
        Assert.DoesNotContain("private detail", output + error.ToString());
    }

    [Theory]
    [InlineData("01234567-89ab-cdef-0123-456789abcdef", "agent_bridge_0123456789abcdef", "01234567-89ab-cdef-0123-456789abcdef", 0)]
    [InlineData("01234567-89ab-cdef-0123-456789abcdef", "agent_bridge_0123456789abcdef", null, 1)]
    [InlineData("0123456789abcdef", "agent_bridge_fedcba9876543210", null, 1)]
    [InlineData("0123456789abcdef", "agent_bridge_0123456789abcdef", null, 0)]
    public async Task Routing_requires_the_exact_published_id_and_device_pin(string id, string node, string? full, int exit)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var args = new[] { "send", "--session-id", id, "--machine", new string('3', 32), "--text", "hello" };
        Assert.Equal(exit, await SendCommands.RunAsync(args, "unused", output, error, "fixture-only", (op, data) =>
        {
            if (op == "fleet.find") { return Task.FromResult(Found(node, full)); }
            if (op == LiteAgentSend.Op) { Assert.Equal(0, exit); }
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D")), ProtocolJson.Options));
        }));
        SingleReply(output);
    }

    [Theory]
    [InlineData("machine", "display name", true)]
    [InlineData("machine", "display name", false)]
    [InlineData("machine", "44444444444444444444444444444444", true)]
    [InlineData("trust", "unverified", true)]
    [InlineData("state", "dead", true)]
    [InlineData("online", false, true)]
    public async Task Malformed_untrusted_or_unpinned_matches_never_send(string field, object value, bool pinned)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var found = Found().Deserialize<Dictionary<string, JsonElement>>()!;
        var row = found["session"].Deserialize<Dictionary<string, JsonElement>>()!;
        row[field] = JsonSerializer.SerializeToElement(value);
        found["session"] = JsonSerializer.SerializeToElement(row);
        var args = pinned ? ById.Concat(["--machine", new string('3', 32)]).ToArray() : ById;
        Assert.Equal(1, await SendCommands.RunAsync(args,
            "unused", output, error, "fixture-only", (op, _) =>
            {
                Assert.NotEqual(LiteAgentSend.Op, op);
                return Task.FromResult(JsonSerializer.SerializeToElement(found));
            }, new StringReader("hello")));
        Assert.Equal("refused", SingleReply(output).GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData("hello")]
    [InlineData("agent.hello")]
    [InlineData("fleet.find")]
    public async Task Pre_send_failures_are_refused_not_uncertain(string failed)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(ById, "unused", output, error, "fixture-only", (op, _) =>
        {
            Assert.NotEqual(LiteAgentSend.Op, op);
            return op == failed ? throw new IOException("private detail") : Task.FromResult(Found());
        }, new StringReader("hello")));
        Assert.Equal("refused", SingleReply(output).GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData(null, 5)]
    [InlineData("fixture-only", 0)]
    public async Task Missing_credentials_or_invalid_stdin_refuse_before_connecting(string? token, int length)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(ById, "unused", output, error, token,
            (_, _) => throw new Xunit.Sdk.XunitException("must not connect"), new StringReader(new string('x', length))));
        Assert.Equal("refused", SingleReply(output).GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stdin_and_files_preserve_text_at_the_existing_limit(bool stdin)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".txt");
        var text = new string('x', 4094) + "\r\n";
        try
        {
            if (!stdin) { await File.WriteAllTextAsync(path, text); }
            using var output = new StringWriter();
            using var error = new StringWriter();
            Assert.Equal(0, await SendCommands.RunAsync([.. ById[..^1], stdin ? "-" : path], "unused", output, error,
                "fixture-only", (op, data) =>
                {
                    if (op == "fleet.find") { return Task.FromResult(Found()); }
                    if (op == LiteAgentSend.Op) { Assert.Equal(text, JsonSerializer.SerializeToElement(data).GetProperty("text").GetString()); }
                    return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D")), ProtocolJson.Options));
                }, new StringReader(text)));
            SingleReply(output);
        }
        finally { if (File.Exists(path)) { File.Delete(path); } }
    }

    [Fact]
    public async Task Piped_bytes_are_decoded_as_utf8_not_the_windows_console_code_page()
    {
        const string text = "\u00e9 \u6f22\u5b57 \ud83d\ude80\r\n";
        using var bytes = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, await SendCommands.RunAsync(ById, "unused", output, error, "fixture-only", (op, data) =>
        {
            if (op == "fleet.find") { return Task.FromResult(Found()); }
            if (op == LiteAgentSend.Op) { Assert.Equal(text, JsonSerializer.SerializeToElement(data).GetProperty("text").GetString()); }
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D")), ProtocolJson.Options));
        }, standardInput: () => bytes));
        SingleReply(output);
    }

    [Theory]
    [InlineData("--session-id", "display name", "--text", "hello")]
    [InlineData("--session-id", "0123456789abcdef", "--text", "hello", "--text-file", "-")]
    [InlineData("--session-id", "0123456789abcdef", "--session", "agent_bridge_0123456789abcdef", "--text", "hello")]
    [InlineData("--session-id", "0123456789abcdef", "--session-id", "0123456789abcdef", "--text", "hello")]
    [InlineData("--session-id", "0123456789abcdef", "--text", "hello", "--priority", "invalid")]
    [InlineData("--session-id", "0123456789abcdef", "--text", "hello", "--priority", "urgent")]
    [InlineData("--session-id", "0123456789abcdef", "--text", "hello", "--priority", "normal", "--urgent")]
    [InlineData("--role", "chief", "--session-id", "0123456789abcdef", "--text", "hello")]
    [InlineData("--role", "chief", "--machine", "33333333333333333333333333333333", "--session", "agent_bridge_0123456789abcdef", "--text", "hello")]
    [InlineData("--role", "not a role", "--text", "hello")]
    public async Task Conflicting_or_invalid_selectors_and_sources_never_connect(params string[] options)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(new[] { "send" }.Concat(options).ToArray(), "unused", output, error,
            "fixture-only", (_, _) => throw new Xunit.Sdk.XunitException("must not connect")));
        Assert.Equal("refused", SingleReply(output).GetProperty("outcome").GetString());
    }

    // Agent attachments (S1): --attach names a file, resolved against the caller's directory, and is repeatable up to the reply limit.
    [Fact]
    public async Task Attach_sends_each_file_as_a_full_path_and_more_than_ten_are_refused()
    {
        JsonElement? body = null;
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, await SendCommands.RunAsync([.. Normal, "--attach", "notes.txt", "--attach", Path.Combine(Path.GetTempPath(), "b.png")], "unused", output, error, "fixture-only", (op, data) =>
        {
            if (op == Ops.Hello) { return Task.FromResult(JsonSerializer.SerializeToElement(new { capabilities = Files })); }
            if (op == LiteAgentSend.Op) { body = JsonSerializer.SerializeToElement(data); }
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D")), ProtocolJson.Options));
        }));
        Assert.Equal([Path.GetFullPath("notes.txt"), Path.Combine(Path.GetTempPath(), "b.png")],
            body!.Value.GetProperty("attachments").EnumerateArray().Select(a => a.GetString()));

        using var tooMany = new StringWriter();
        var eleven = Enumerable.Range(0, 11).SelectMany(i => new[] { "--attach", $"f{i}.txt" });
        Assert.Equal(1, await SendCommands.RunAsync([.. Normal, .. eleven], "unused", tooMany, error, "fixture-only",
            (_, _) => throw new Xunit.Sdk.XunitException("must not send")));
        Assert.Equal("invalidArgument", SingleReply(tooMany).GetProperty("code").GetString());
    }

    // #7679: an older host's agent.send drops files (and message.md), delivering only the note, so both are refused without its capability.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Files_or_long_text_to_a_host_whose_agent_send_does_not_take_files_are_refused_without_sending(bool longText)
    {
        var calls = new List<string>();
        using var output = new StringWriter();
        using var error = new StringWriter();
        string[] args = longText ? [.. Normal[..^1], new string('x', 5000)] : [.. Normal, "--attach", "notes.txt"];
        Assert.Equal(1, await SendCommands.RunAsync(args, "unused", output, error, "fixture-only", (op, _) =>
        {
            calls.Add(op);
            return op == LiteAgentSend.Op ? throw new Xunit.Sdk.XunitException("must not send")
                : Task.FromResult(JsonSerializer.SerializeToElement(new { machine = new { id = new string('4', 32) }, capabilities = new[] { "sessions.read" } }));
        }));
        Assert.Equal(Ops.Hello, calls[0]);
        Assert.DoesNotContain(LiteAgentSend.Op, calls);
        var reply = SingleReply(output);
        Assert.Equal("unsupported", reply.GetProperty("code").GetString());
        Assert.True(reply.GetProperty("nothingSent").GetBoolean());
    }

    static JsonElement SingleReply(StringWriter output)
    {
        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        return JsonDocument.Parse(lines[0]).RootElement.Clone();
    }

    static readonly DateTimeOffset DeliveredAt = new(2026, 12, 8, 8, 0, 7, TimeSpan.FromHours(-8));

    [Fact]
    public async Task AgentLiteSender_returns_At_in_LiteOutcome_and_LiteSendReply_carries_it()
    {
        var run = await DeliveryTimeRun();
        Assert.Equal(DeliveredAt, JsonSerializer.SerializeToElement(run.Outcome, ProtocolJson.Options).GetProperty("at").GetDateTimeOffset());
        Assert.Equal(DeliveredAt, JsonSerializer.SerializeToElement(run.PipeReply, ProtocolJson.Options).GetProperty("at").GetDateTimeOffset());
    }

    [Fact]
    public async Task The_send_command_prints_the_delivery_time_for_a_delivered_outcome()
    {
        var run = await DeliveryTimeRun();
        Assert.Equal(0, run.Exit);
        var at = run.Reply.GetProperty("at").GetDateTimeOffset();
        Assert.Equal(DeliveredAt, at);
        Assert.Equal(TimeSpan.Zero, at.Offset);
    }

    [Fact]
    public async Task An_ack_without_At_still_parses_and_prints_no_time()
    {
        var run = await DeliveryTimeRun(withTime: false);
        Assert.Equal(0, run.Exit);
        Assert.Equal("acknowledged", run.Reply.GetProperty("outcome").GetString());
        Assert.False(run.Reply.TryGetProperty("at", out _));
    }

    [Fact]
    public async Task A_dropped_target_ended_message_reports_refused_with_code_targetEnded()
    {
        var run = await DeliveryTimeRun(status: "refused", code: "targetEnded");
        Assert.Equal(1, run.Exit);
        Assert.Equal(("refused", "targetEnded"), (run.Reply.GetProperty("outcome").GetString(), run.Reply.GetProperty("code").GetString()));
        Assert.False(run.Reply.TryGetProperty("at", out _));
    }

    [Theory]
    [InlineData("pending", "queued")]
    [InlineData("queued", "queued")]
    [InlineData("unconfirmed", "unconfirmed")]
    [InlineData("refused", "refused")]
    public async Task Non_delivered_acknowledgements_never_claim_delivery_time(string status, string outcome)
    {
        var run = await DeliveryTimeRun(status: status);
        Assert.False(JsonSerializer.SerializeToElement(run.Outcome, ProtocolJson.Options).TryGetProperty("at", out _));
        Assert.Equal(outcome, run.Reply.GetProperty("outcome").GetString());
        Assert.False(run.Reply.TryGetProperty("at", out _));
    }

    static async Task<(int Exit, JsonElement Reply, LiteOutcome Outcome, LiteSendReply? PipeReply)> DeliveryTimeRun(
        bool withTime = true, string status = "delivered", string? code = null)
    {
        var folder = Path.Combine(Path.GetTempPath(), "delivery-time-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var point = key.ExportParameters(false).Q;
            var link = new TimedReceiver(withTime, status, code);
            var credentials = new AgentCredentials(folder, link.Self);
            var channel = new AgentPipeLaunchTests.Chan();
            var started = DateTimeOffset.UtcNow;
            var token = credentials.Mint("sender-session", "fixture", 100, started, AgentProtocol.ScopeRead);
            credentials.Accept(channel, credentials.Check(token, new ProcessAncestry([new PeerProcess(100, started, "agent.exe")], true)).Accepted!);
            var sender = new AgentLiteSender(link, link, credentials.IsLive,
                () => (new EcdsaEnvelopeSigner(key), [4, .. point.X!, .. point.Y!]), TimedReceiver.Static);
            var outcome = await sender.SendAsync(credentials.Of(channel)!,
                new LiteSendInput(new string('3', 32), "agent_bridge_0123456789abcdef", "hello"), default);
            LiteSendReply? pipeReply = null;
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = await SendCommands.RunAsync(Normal, "unused", output, error, "fixture-only", async (op, data) =>
            {
                if (op != LiteAgentSend.Op) { return JsonSerializer.SerializeToElement(new { }); }
                pipeReply = Assert.IsType<LiteSendReply>(await LiteAgentSend.HandleAsync(credentials, sender, channel,
                    JsonSerializer.SerializeToElement(data, ProtocolJson.Options), windows: true, appendAttempt: (_, _) => true));
                return JsonSerializer.SerializeToElement(pipeReply, ProtocolJson.Options);
            });
            return (exit, SingleReply(output), outcome, pipeReply);
        }
        finally { Directory.Delete(folder, true); }
    }

    // #6873: each busy retry is a fresh agent.send, so the host's sender reads the fleet flag again; turned off during the wait, nothing more is sent.
    [Fact]
    public async Task A_fleet_flag_turned_off_during_a_busy_wait_refuses_the_next_attempt()
    {
        var folder = Path.Combine(Path.GetTempPath(), "fleet-busy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var point = key.ExportParameters(false).Q;
            var link = new TimedReceiver(true, "delivered", null);
            var credentials = new AgentCredentials(folder, link.Self);
            var channel = new AgentPipeLaunchTests.Chan();
            var started = DateTimeOffset.UtcNow;
            credentials.Accept(channel, credentials.Check(credentials.Mint("sender-session", "fixture", 100, started, AgentProtocol.ScopeRead),
                new ProcessAncestry([new PeerProcess(100, started, "agent.exe")], true)).Accepted!);
            var flags = new FleetFlags(folder, link.Self);
            var sender = new AgentLiteSender(new FleetMode(link, flags), link, credentials.IsLive,
                () => (new EcdsaEnvelopeSigner(key), [4, .. point.X!, .. point.Y!]), TimedReceiver.Static);
            var attempts = 0;
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = await SendCommands.RunAsync(Normal, "unused", output, error, "fixture-only", async (op, data) =>
            {
                if (op != LiteAgentSend.Op) { return JsonSerializer.SerializeToElement(new { }); }
                if (attempts++ == 0) { return JsonSerializer.SerializeToElement(new LiteSendReply("refused", LiteCodes.Busy, Guid.NewGuid().ToString("D"), NothingSent: true), ProtocolJson.Options); }
                return JsonSerializer.SerializeToElement(await LiteAgentSend.HandleAsync(credentials, sender, channel,
                    JsonSerializer.SerializeToElement(data, ProtocolJson.Options), windows: true, appendAttempt: (_, _) => true), ProtocolJson.Options);
            }, busyRetryDelay: _ => { flags.Set(false, true, DateTimeOffset.UtcNow, link.Self); return Task.CompletedTask; });
            Assert.Equal((1, 2, 0), (exit, attempts, link.Sent));
            Assert.Equal(("refused", "off"), (SingleReply(output).GetProperty("outcome").GetString(), SingleReply(output).GetProperty("code").GetString()));
        }
        finally { Directory.Delete(folder, true); }
    }

    sealed class TimedReceiver(bool withTime, string status, string? code) : ILiteLink, ILiteMode
    {
        public static readonly byte[] Static = new byte[32];
        public string Self => Wire.DeviceId(Static);
        public string Account => new('a', 32);
        public IReadOnlyList<PresenceEntry> Presence => [new(new string('3', 32), "receiver", "host", DateTimeOffset.UnixEpoch)];
        public bool On => true;
        public long KillEpoch => 0;
        public void TurnOff(string why) => throw new InvalidOperationException("unexpected kill");
        public void RaiseEpoch(long epoch) => throw new InvalidOperationException("unexpected epoch");
        public int Sent;
        public Task<LiteAck> SendAsync(string peerId, string account, object request, CancellationToken ct)
        {
            Sent++;
            var body = JsonSerializer.SerializeToElement(request);
            Assert.True(Codec.TryBase64Url(body.GetProperty("envelope").GetString()!, out var bytes));
            var envelope = Envelope.Parse(bytes);
            var ack = new Dictionary<string, object?> { ["status"] = status, ["code"] = code, ["request"] = envelope.Body.Request, ["killEpoch"] = 0 };
            if (withTime) { ack["at"] = DeliveredAt; }
            return Task.FromResult(JsonSerializer.SerializeToElement(ack).Deserialize<LiteAck>()!);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_caller_request_id_reaches_the_same_send_op_for_first_send_reoffer_and_new_send(bool byId, bool expects)
    {
        var first = Guid.NewGuid().ToString("D");
        var next = Guid.NewGuid().ToString("D");
        var correlation = expects ? Guid.NewGuid() : (Guid?)null;
        var sends = new List<string>();
        var args = byId ? new[] { "send", "--session-id", FullId, "--text", "hello" } : Normal;
        if (expects) { args = [.. args, "--expects-reply"]; }
        foreach (var (request, outcome, exit) in new[] { (first, "queued", 6), (first, "delivered", 0), (next, "pending", 6) })
        {
            var calls = new List<string>();
            using var output = new StringWriter();
            using var error = new StringWriter();
            var receipt = new LiteSendReply(outcome, "host-code", request, correlation);
            Assert.Equal(exit, await SendCommands.RunAsync([.. args, "--request-id", request],
                "unused", output, error, "fixture-only", (op, data) =>
                {
                    calls.Add(op);
                    if (op == LiteAgentSend.Op)
                    {
                        var json = JsonSerializer.SerializeToElement(data, ProtocolJson.Options);
                        sends.Add(json.GetProperty("request").GetString()!);
                        Assert.Equal(request, sends[^1]);
                        Assert.Equal("hello", json.GetProperty("text").GetString());
                    }
                    return Task.FromResult(op == FleetList.FindOp ? Found(sessionId: FullId)
                        : JsonSerializer.SerializeToElement(receipt, ProtocolJson.Options));
                }));
            Assert.Equal(byId
                ? new[] { Ops.Hello, AgentProtocol.Hello, FleetList.FindOp, FleetList.FindOp, LiteAgentSend.Op }
                : new[] { Ops.Hello, AgentProtocol.Hello, LiteAgentSend.Op }, calls);
            var reported = receipt with { Outcome = outcome == "delivered" ? "acknowledged" : "queued" };
            Assert.Equal(JsonSerializer.Serialize(reported, ProtocolJson.Options), SingleReply(output).GetRawText());
            Assert.Equal("", error.ToString());
        }
        Assert.Equal(new[] { first, first, next }, sends);
    }

    [Theory]
    [InlineData("--request-id")]
    [InlineData("--request-id", "")]
    [InlineData("--request-id", "not-a-uuid")]
    [InlineData("--request-id", "00000000-0000-0000-0000-000000000000")]
    [InlineData("--request-id", "0123456789abcdef0123456789abcdef")]
    [InlineData("--request-id", "01234567-89AB-CDEF-0123-456789ABCDEF")]
    [InlineData("--request-id", " 01234567-89ab-cdef-0123-456789abcdef ")]
    [InlineData("--request-id", FullId, "--request-id", FullId)]
    public async Task Invalid_or_duplicate_request_ids_never_connect(params string[] tail)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync([.. Normal, .. tail], "unused", output, error,
            "fixture-only", (_, _) => throw new Xunit.Sdk.XunitException("must not connect")));
        Assert.Equal("invalidArgument", SingleReply(output).GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_replay_refusal_with_a_caller_request_id_preserves_the_host_code_and_legacy_exit()
    {
        var request = Guid.NewGuid().ToString("D");
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync([.. Normal, "--request-id", request],
            "unused", output, error, "fixture-only", (_, _) => Task.FromResult(
                JsonSerializer.SerializeToElement(new LiteSendReply("refused", "replay", request), ProtocolJson.Options))));
        var reply = SingleReply(output);
        Assert.Equal(("refused", "replay", request),
            (reply.GetProperty("outcome").GetString(), reply.GetProperty("code").GetString(), reply.GetProperty("request").GetString()));
    }

    [Theory]
    [InlineData("delivered")]
    [InlineData("refused")]
    public async Task A_receipt_for_another_request_id_is_unconfirmed_not_the_callers_outcome(string outcome)
    {
        var sends = 0;
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(2, await SendCommands.RunAsync([.. Normal, "--request-id", Guid.NewGuid().ToString("D")],
            "unused", output, error, "fixture-only", (op, _) =>
            {
                if (op == LiteAgentSend.Op) { sends++; }
                return Task.FromResult(JsonSerializer.SerializeToElement(
                    new LiteSendReply(outcome, null, Guid.NewGuid().ToString("D")), ProtocolJson.Options));
            }));
        Assert.Equal(1, sends);
        Assert.Equal("unconfirmed", SingleReply(output).GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task A_vouched_busy_retry_preserves_the_caller_request_id()
    {
        var request = Guid.NewGuid().ToString("D");
        var sends = 0;
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, await SendCommands.RunAsync([.. Normal, "--request-id", request],
            "unused", output, error, "fixture-only", (op, data) =>
            {
                if (op == LiteAgentSend.Op)
                {
                    sends++;
                    Assert.Equal(request, JsonSerializer.SerializeToElement(data, ProtocolJson.Options).GetProperty("request").GetString());
                }
                return Task.FromResult(JsonSerializer.SerializeToElement(sends == 1
                    ? new LiteSendReply("refused", "busy", request, NothingSent: true)
                    : new LiteSendReply("delivered", null, request), ProtocolJson.Options));
            }, busyRetryDelay: _ => Task.CompletedTask));
        Assert.Equal(2, sends);
        Assert.Equal(request, SingleReply(output).GetProperty("request").GetString());
    }

    [Theory]
    [InlineData("normal", null)]
    [InlineData("urgent", "release blocked")]
    public async Task Explicit_priority_uses_the_shared_send_fields(string priority, string? reason)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var args = Normal.Concat(["--priority", priority]).ToArray();
        if (reason is not null) { args = [.. args, "--reason", reason]; }
        Assert.Equal(0, await SendCommands.RunAsync(args, "unused", output, error, "fixture-only", (op, data) =>
        {
            if (op == LiteAgentSend.Op)
            {
                var json = JsonSerializer.SerializeToElement(data);
                Assert.Equal(priority, json.GetProperty("priority").GetString());
                Assert.Equal(reason, json.GetProperty("reason").GetString());
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D")), ProtocolJson.Options));
        }));
    }

    [Theory]
    [InlineData(false, "delivered", "acknowledged", 0)]
    [InlineData(true, "pending", "queued", 6)]
    [InlineData(true, "queued", "queued", 6)]
    [InlineData(true, "unconfirmed", "unconfirmed", 2)]
    [InlineData(true, "refused", "refused", 1)]
    [InlineData(false, "off", "refused", 1)]
    [InlineData(false, "undeliverable", "refused", 1)]
    public async Task Send_authenticates_then_forwards_priority_without_claiming_delivery(bool urgent, string outcome, string reported, int exit)
    {
        var calls = new List<string>();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var args = urgent ? Normal.Concat(["--urgent", "--reason", "release blocked"]).ToArray() : Normal;
        var result = await SendCommands.RunAsync(args, "unused", output, error, "fixture-only", (op, data) =>
        {
            calls.Add(op);
            if (op == LiteAgentSend.Op)
            {
                var json = JsonSerializer.SerializeToElement(data, ProtocolJson.Options);
                Assert.Equal("hello", json.GetProperty("text").GetString());
                Assert.Equal(urgent ? "urgent" : "normal", json.GetProperty("priority").GetString());
                if (urgent) { Assert.Equal("release blocked", json.GetProperty("reason").GetString()); }
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply(outcome, "public-code-fixture", Guid.NewGuid().ToString("D")), ProtocolJson.Options));
        });
        Assert.Equal(exit, result);
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, LiteAgentSend.Op }, calls);
        Assert.DoesNotContain("fixture-only", output + error.ToString());
        using var reply = JsonDocument.Parse(output.ToString());
        Assert.Equal(reported, reply.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("public-code-fixture", reply.RootElement.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "private-discard-reason-fixture")]
    [InlineData(true, "private-discard-reason-fixture")]
    public async Task Discarded_reports_unconfirmed_without_private_code_or_another_send(bool urgent, string? code)
    {
        var request = Guid.NewGuid().ToString("D").ToUpperInvariant();
        var calls = new List<string>();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var args = urgent ? Normal.Concat(["--urgent", "--reason", "release blocked"]).ToArray() : Normal;
        var result = await SendCommands.RunAsync(args, "unused", output, error, "fixture-only", (op, data) =>
        {
            calls.Add(op);
            if (op == Ops.Hello) { Assert.Null(data); }
            if (op == AgentProtocol.Hello)
            {
                Assert.Equal("fixture-only", Assert.IsType<AgentHelloRequest>(data).Token);
            }
            if (op == LiteAgentSend.Op)
            {
                var json = JsonSerializer.SerializeToElement(data, ProtocolJson.Options);
                Assert.Equal(new string('3', 32), json.GetProperty("machine").GetString());
                Assert.Equal("agent_bridge_0123456789abcdef", json.GetProperty("session").GetString());
                Assert.Equal("hello", json.GetProperty("text").GetString());
                Assert.Equal(urgent ? "urgent" : "normal", json.GetProperty("priority").GetString());
                Assert.Equal(urgent ? "release blocked" : null,
                    json.TryGetProperty("reason", out var reason) ? reason.GetString() : null);
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("discarded", code, request), ProtocolJson.Options));
        });
        Assert.Equal(2, result);
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, LiteAgentSend.Op }, calls);
        Assert.NotEmpty(output.ToString());
        using var reply = JsonDocument.Parse(output.ToString());
        Assert.Equal("unconfirmed", reply.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(request, reply.RootElement.GetProperty("request").GetString());
        Assert.True(!reply.RootElement.TryGetProperty("code", out var emittedCode) || emittedCode.ValueKind == JsonValueKind.Null);
        Assert.Equal("", error.ToString());
        Assert.DoesNotContain("fixture-only", output + error.ToString());
        if (code is not null) { Assert.DoesNotContain(code, output + error.ToString()); }
    }

    [Theory]
    [InlineData("future-outcome", "12345678-1234-1234-1234-123456789abc")]
    [InlineData("discarded", "not-a-uuid")]
    [InlineData("discarded", null)]
    [InlineData("discarded", "")]
    [InlineData("discarded", "00000000-0000-0000-0000-000000000000")]
    public async Task Unknown_outcomes_and_invalid_discarded_requests_stay_uncertain_without_discarded_json_or_retry(string outcome, string? request)
    {
        var calls = new List<string>();
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(2, await SendCommands.RunAsync(Normal, "unused", output, error, "fixture-only", (op, _) =>
        {
            calls.Add(op);
            var reply = new Dictionary<string, string> { ["outcome"] = outcome, ["code"] = "private-discard-reason-fixture" };
            if (request is not null) { reply["request"] = request; }
            return Task.FromResult(JsonSerializer.SerializeToElement(reply, ProtocolJson.Options));
        }));
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, LiteAgentSend.Op }, calls);
        using var failure = JsonDocument.Parse(output.ToString());
        Assert.Equal("unconfirmed", failure.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("unconfirmed", failure.RootElement.GetProperty("code").GetString());
        Assert.Equal("", failure.RootElement.GetProperty("request").GetString());
        Assert.Contains("unconfirmed; do not resend; JsonException", error.ToString());
        Assert.DoesNotContain("fixture-only", output + error.ToString());
        Assert.DoesNotContain("private-discard-reason-fixture", output + error.ToString());
    }

    [Theory]
    [InlineData("--urgent")]
    [InlineData("--reason", "alone")]
    [InlineData("--urgent", "--urgent", "--reason", "duplicate")]
    [InlineData("--urgent", "--reason", " ")]
    [InlineData("--unknown", "value")]
    public async Task Invalid_options_never_connect(params string[] tail)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(Normal.Concat(tail).ToArray(), "unused", output, error,
            "fixture-only", (_, _) => throw new Xunit.Sdk.XunitException("must not connect")));
    }

    [Fact]
    public async Task Urgent_without_a_reason_names_the_missing_reason()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(Normal.Concat(["--urgent"]).ToArray(), "unused", output, error,
            "fixture-only", (_, _) => throw new Xunit.Sdk.XunitException("must not connect")));
        Assert.Contains("send: refused: badPriority: urgent needs a nonblank reason", error.ToString());
        Assert.Contains("--reason <text>", error.ToString());
    }

    [Theory]
    [InlineData("--force is the flag to use", null)]
    [InlineData("--urgent=a=b", "--reason=why")]
    [InlineData("  text=a=b  ", "  reason=a=b  ")]
    public async Task Literal_text_and_reason_are_forwarded_verbatim(string text, string? reason)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var sends = 0;
        var args = Normal[..^2].Concat(["--text=" + text]);
        if (reason is not null) { args = args.Concat(["--urgent", "--reason=" + reason]); }
        Assert.Equal(0, await SendCommands.RunAsync(args.ToArray(), "unused", output, error, "fixture-only", (op, data) =>
        {
            if (op == LiteAgentSend.Op)
            {
                sends++;
                var json = JsonSerializer.SerializeToElement(data, ProtocolJson.Options);
                Assert.Equal(text, json.GetProperty("text").GetString());
                Assert.Equal(reason, json.TryGetProperty("reason", out var value) ? value.GetString() : null);
                Assert.Equal(reason is null ? "normal" : "urgent", json.GetProperty("priority").GetString());
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D")), ProtocolJson.Options));
        }));
        Assert.Equal(1, sends);
    }

    [Theory]
    [InlineData("--text")]
    [InlineData("--text", "--urgent", "--reason", "why")]
    [InlineData("--text=")]
    [InlineData("--text=hello", "--urgent", "--reason=")]
    [InlineData("--text=hello", "--urgent", "--reason")]
    [InlineData("--text=hello", "--urgent", "--reason", "--profile", "other")]
    [InlineData("--text=hello", "--text", "again")]
    [InlineData("--text", "hello", "--text=again")]
    [InlineData("--text=hello", "--urgent", "--reason=why", "--reason", "again")]
    [InlineData("--text=hello", "--urgent", "--reason", "why", "--reason=again")]
    [InlineData("--text=hello", "--reason=why")]
    public async Task Literal_forms_preserve_missing_value_validation_and_reject_duplicates(params string[] options)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(Normal[..^2].Concat(options).ToArray(), "unused", output, error,
            "fixture-only", (_, _) => throw new Xunit.Sdk.XunitException("must not connect")));
    }

    [Fact]
    public async Task A_delivered_reply_without_a_request_id_stays_uncertain()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(2, await SendCommands.RunAsync(Normal, "unused", output, error, "fixture-only",
            (_, _) => Task.FromResult(JsonSerializer.SerializeToElement(new { outcome = "delivered" }))));
        Assert.Equal("unconfirmed", SingleReply(output).GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData(256, 0)]
    [InlineData(257, 1)]
    public async Task Urgent_reason_obeys_the_journal_bound(int length, int expected)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(expected, await SendCommands.RunAsync(Normal.Concat(["--urgent", "--reason", new string('x', length)]).ToArray(),
            "unused", output, error, "fixture-only", (_, _) => Task.FromResult(JsonSerializer.SerializeToElement(
                new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D")), ProtocolJson.Options))));
    }

    [Fact]
    public async Task Losing_the_send_reply_is_uncertain_and_never_retried()
    {
        var sends = 0;
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(2, await SendCommands.RunAsync(Normal, "unused", output, error, "fixture-only", (op, _) =>
        {
            if (op == LiteAgentSend.Op) { sends++; throw new IOException("private detail"); }
            return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
        }));
        Assert.Equal(1, sends);
        Assert.Contains("unconfirmed", error.ToString());
        Assert.DoesNotContain("private detail", error.ToString());
    }

    [Theory]
    [InlineData("agent.send", "refused: badSession: session is agent_bridge_ and 16 lowercase hex digits", 2)]
    [InlineData("agent.send", "refused: auditUnwritable: the terminal agent audit outcome could not be written; the message may have been sent", 2)]
    [InlineData("agent.hello", "refused: expired credential", 1)]
    public async Task Host_refusals_preserve_the_reason_exit_code_and_delivery_warning(string stage, string reason, int expected)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var calls = new List<string>();
        var code = await SendCommands.RunAsync(Normal, "unused", output, error, "fixture-credential", (op, _) =>
        {
            calls.Add(op);
            if (op == stage) { throw new HostErrorException(reason); }
            return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
        });
        Assert.Equal(expected, code);
        Assert.Equal(expected == 2 ? "unconfirmed" : "refused", SingleReply(output).GetProperty("outcome").GetString());
        Assert.Equal($"send: {(expected == 2 ? "unconfirmed; do not resend" : "not sent")}; {reason}{Environment.NewLine}", error.ToString());
        Assert.Equal(stage == AgentProtocol.Hello ? new[] { "hello", "agent.hello" } : ["hello", "agent.hello", "agent.send"], calls);
    }

    [Fact]
    public async Task Host_diagnostics_are_scrubbed_without_losing_the_refusal_reason()
    {
        const string credential = "abat1_fixture_credential_not_real";
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(2, await SendCommands.RunAsync(Normal, "unused", output, error, credential,
            (op, _) => op == LiteAgentSend.Op
                ? throw new HostErrorException($"refused: auditFailed:\u001b[31m audit unavailable\u001b[0m\n{credential}")
                : Task.FromResult(JsonSerializer.SerializeToElement(new { }))));
        Assert.Contains("refused: auditFailed: audit unavailable [redacted]", error.ToString());
        Assert.DoesNotContain(credential, error.ToString());
        Assert.DoesNotContain("\u001b", error.ToString(), StringComparison.Ordinal);
        Assert.StartsWith("send: unconfirmed; do not resend; ", error.ToString());
    }

    [Theory]
    [InlineData("agent.hello", 1, "not sent")]
    [InlineData("agent.send", 2, "unconfirmed; do not resend")]
    public async Task Transport_failures_keep_conservative_warnings_without_exposing_exception_details(string stage, int expected, string warning)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(expected, await SendCommands.RunAsync(Normal, "unused", output, error, "fixture-credential",
            (op, _) => op == stage ? throw new TimeoutException("private transport detail")
                : Task.FromResult(JsonSerializer.SerializeToElement(new { }))));
        Assert.Equal($"send: {warning}; TimeoutException{Environment.NewLine}", error.ToString());
        Assert.Equal(expected == 2 ? "unconfirmed" : "refused", SingleReply(output).GetProperty("outcome").GetString());
    }

    // u69: over 4096 characters, the CLI saves the text whole and sends a note naming the file to a session on this host;
    // to another machine (owner rule, no length limit) it goes whole as an attached message.md instead, and no file is saved.
    [Theory]
    [InlineData("inline", true, true)]
    [InlineData("stdin", true, true)]
    [InlineData("file", false, true)]
    [InlineData("inline", true, false)]
    [InlineData("stdin", false, false)]
    [InlineData("file", true, false)]
    public async Task Long_text_goes_whole_as_a_saved_file_to_this_host_and_as_an_attached_message_md_to_another(string source, bool byId, bool local)
    {
        var text = string.Concat(Enumerable.Repeat("line of a long message\n", 400)) + "the end";
        var self = new string('3', 32);
        var root = Path.Combine(Path.GetTempPath(), "lm-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "input.txt");
        Directory.CreateDirectory(root);
        try
        {
            if (source == "file") { await File.WriteAllTextAsync(path, text); }
            var selector = byId ? new[] { "send", "--session-id", "0123456789abcdef" } : Normal[..^2];
            var args = selector.Concat(source == "inline" ? ["--text=" + text] : new[] { "--text-file", source == "stdin" ? "-" : path }).ToArray();
            string? sentText = null;
            string[]? files = null;
            string? spilled = null;
            using var input = new StringReader(text);
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = await SendCommands.RunAsync(args, root, output, error, "fixture-only", (op, data) =>
            {
                if (op == Ops.Hello) { return Task.FromResult(JsonSerializer.SerializeToElement(new { protocol = 1, machine = new { id = local ? self : new string('4', 32) }, capabilities = Files })); }
                if (op == FleetList.FindOp) { return Task.FromResult(Found()); }
                if (op == LiteAgentSend.Op)
                {
                    var body = JsonSerializer.SerializeToElement(data, ProtocolJson.Options);
                    sentText = body.GetProperty("text").GetString();
                    files = body.TryGetProperty("attachments", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().Select(f => f.GetString()!).ToArray() : null;
                    if (files is [var one]) { spilled = File.ReadAllText(one); }
                    return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D")), ProtocolJson.Options));
                }
                return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
            }, input);
            var saved = Path.Combine(root, LongMessages.Folder);
            Assert.Equal(0, exit);
            Assert.True(sentText!.Length <= LiteAgentSend.MaxText);
            if (local)
            {
                var file = Assert.Single(Directory.GetFiles(saved));
                Assert.Equal(LongMessages.Header(self + "/agent_bridge_0123456789abcdef") + text, await File.ReadAllTextAsync(file));
                Assert.Equal(LongMessages.Note(file, text.Length), sentText);
                Assert.Null(files);
            }
            else
            {
                Assert.False(Directory.Exists(saved));
                var md = Assert.Single(files!);
                Assert.Equal(SendCommands.LongMessage.Name, Path.GetFileName(md));
                Assert.Equal(text, spilled);
                Assert.Equal(SendCommands.LongMessage.Note(text.Length), sentText);
                Assert.False(Directory.Exists(Path.GetDirectoryName(md)));
            }
            Assert.DoesNotContain(text, output + error.ToString());
        }
        finally { Directory.Delete(root, true); }
    }

    // Owner rule, no length limit: over the host's text cap, the whole text goes as an attached message.md and the text is a note naming it.
    [Theory]
    [InlineData("stdin", false)]
    [InlineData("file", true)]
    public async Task Long_text_goes_whole_as_an_attached_message_md_with_a_note_and_the_file_is_removed_after(string source, bool byId)
    {
        var text = "\u00e9 " + new string('x', 70_000) + "\r\nend \ud83d\ude80";
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".txt");
        var other = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".log");
        string? spilled = null;
        try
        {
            if (source == "file") { await File.WriteAllTextAsync(path, text); }
            await File.WriteAllTextAsync(other, "log");
            var selector = byId ? new[] { "send", "--session-id", "0123456789abcdef" } : Normal[..^2];
            var args = selector.Concat(source == "inline" ? ["--text=" + text] : new[] { "--text-file", source == "stdin" ? "-" : path })
                .Concat(["--attach", other]).ToArray();
            using var input = new StringReader(text);
            using var output = new StringWriter();
            using var error = new StringWriter();
            Assert.Equal(0, await SendCommands.RunAsync(args, "unused", output, error, "fixture-only", (op, data) =>
            {
                if (op == Ops.Hello) { return Task.FromResult(JsonSerializer.SerializeToElement(new { capabilities = Files })); }
                if (op == "fleet.find") { return Task.FromResult(Found()); }
                if (op == LiteAgentSend.Op)
                {
                    var body = JsonSerializer.SerializeToElement(data);
                    var files = body.GetProperty("attachments").EnumerateArray().Select(f => f.GetString()!).ToArray();
                    Assert.Equal(other, files[0]);
                    spilled = Assert.Single(files[1..]);
                    Assert.Equal(SendCommands.LongMessage.Name, Path.GetFileName(spilled));
                    Assert.Equal(text, File.ReadAllText(spilled, new System.Text.UTF8Encoding(false, true)));
                    Assert.Equal(SendCommands.LongMessage.Note(System.Text.Encoding.UTF8.GetByteCount(text)), body.GetProperty("text").GetString());
                }
                return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D")), ProtocolJson.Options));
            }, input));
            Assert.Equal("acknowledged", SingleReply(output).GetProperty("outcome").GetString());
            Assert.NotNull(spilled);
            Assert.False(Directory.Exists(Path.GetDirectoryName(spilled)));
        }
        finally { File.Delete(path); File.Delete(other); }
    }

    // To another machine, a long text with ten attachments already has no room for message.md: refused, nothing sent or echoed.
    [Fact]
    public async Task Long_text_with_ten_attachments_already_to_another_machine_is_refused_textTooLong_without_sending_or_echoing_content()
    {
        var text = new string('x', 4097);
        var args = new[] { "send", "--session-id", "0123456789abcdef", "--text=" + text }
            .Concat(Enumerable.Range(0, 10).SelectMany(i => new[] { "--attach", Path.Combine(Path.GetTempPath(), $"f{i}.txt") })).ToArray();
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(args, "unused", output, error, "fixture-only", (op, _) =>
            op == LiteAgentSend.Op ? throw new Xunit.Sdk.XunitException("must not send")
            : Task.FromResult(op == Ops.Hello ? JsonSerializer.SerializeToElement(new { machine = new { id = new string('4', 32) }, capabilities = Files })
                : op == FleetList.FindOp ? Found() : JsonSerializer.SerializeToElement(new { }))));
        var reply = SingleReply(output);
        Assert.Equal("refused", reply.GetProperty("outcome").GetString());
        Assert.Equal("textTooLong", reply.GetProperty("code").GetString());
        Assert.True(reply.GetProperty("nothingSent").GetBoolean());
        Assert.StartsWith("send: refused; textTooLong: text is over 4096 characters and the message already carries 10 attachments", error.ToString());
        Assert.DoesNotContain(text, output + error.ToString());
    }

    // #7679 review: eleven attachments stay invalidArgument (not textTooLong), and text whose UTF-8 is over the direct-attachment limit
    // is refused before message.md is written, though its character count is under it.
    [Fact]
    public async Task Long_text_with_eleven_attachments_is_invalid_and_text_over_the_byte_limit_is_refused_before_staging()
    {
        static Task<JsonElement> Never(string op, object? data) => throw new Xunit.Sdk.XunitException("must not reach the host");
        var eleven = Enumerable.Range(0, 11).Select(i => Path.Combine(Path.GetTempPath(), $"f{i}.txt")).ToList();
        var (reply, _) = await SendCommands.ExecuteAsync(new(null, null, "0123456789abcdef", new string('x', 4097), Attachments: eleven),
            "unused", "default", null, Never, TextWriter.Null);
        Assert.Equal("invalidArgument", reply.Code);
        var parent = Directory.CreateTempSubdirectory().FullName;
        try
        {
            (reply, _) = await SendCommands.ExecuteAsync(new(null, null, "0123456789abcdef", new string('\u20ac', (int)(AttachmentLimits.DirectBytes / 3) + 1)),
                "unused", "default", null, Never, TextWriter.Null, spillParent: parent);
            Assert.Equal(("refused", "textTooLong"), (reply.Outcome, reply.Code));
            Assert.Empty(Directory.EnumerateFileSystemEntries(parent));
        }
        finally { Directory.Delete(parent, true); }
    }

    // Q8 P1: under a shared parent whose DACL lets Everyone read, message.md's folder is made private (protected, owner-only) before
    // the text is written, so no other account can read it during the send; both are gone after.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task Long_text_staged_as_message_md_under_an_everyone_readable_parent_is_readable_only_by_this_user()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var parent = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var shared = new DirectorySecurity();
        shared.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags both = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        shared.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, both, PropagationFlags.None, AccessControlType.Allow));
        shared.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.ReadAndExecute, both, PropagationFlags.None, AccessControlType.Allow));
        Directory.CreateDirectory(parent);
        new DirectoryInfo(parent).SetAccessControl(shared);
        var text = new string('y', 5000);
        string? md = null, seen = null;
        var protectedFolder = false;
        var grantees = new List<IdentityReference>();
        try
        {
            using var error = new StringWriter();
            var (_, exit) = await SendCommands.ExecuteAsync(new(null, null, "0123456789abcdef", text), "unused", "default", null, (op, data) =>
            {
                if (op == Ops.Hello) { return Task.FromResult(JsonSerializer.SerializeToElement(new { capabilities = Files })); }
                if (op == FleetList.FindOp) { return Task.FromResult(Found()); }
                md = JsonSerializer.SerializeToElement(data, ProtocolJson.Options).GetProperty("attachments")[0].GetString()!;
                var folder = new DirectoryInfo(Path.GetDirectoryName(md)!).GetAccessControl();
                protectedFolder = folder.AreAccessRulesProtected;
                foreach (var acl in new FileSystemSecurity[] { folder, new FileInfo(md).GetAccessControl() })
                {
                    foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier))) { grantees.Add(rule.IdentityReference); }
                }
                seen = File.ReadAllText(md);
                return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D")), ProtocolJson.Options));
            }, error, spillParent: parent);
            Assert.Equal(0, exit);
            Assert.Equal(parent, Path.GetDirectoryName(Path.GetDirectoryName(md)));
            Assert.Equal(text, seen);
            Assert.True(protectedFolder);
            Assert.NotEmpty(grantees);
            Assert.All(grantees, g => Assert.Equal(WindowsIdentity.GetCurrent().User, g));
            Assert.Empty(Directory.GetFileSystemEntries(parent));
        }
        finally { Directory.Delete(parent, true); }
    }

    // #7679 review (HjPmq): a send the host has not acknowledged (the wait timed out) may still be reading message.md, so it is kept; the
    // next long send reaps a leftover folder only once no host operation can still read it (ReapAfter), and leaves a recent one.
    [Fact]
    public async Task An_unacknowledged_long_send_keeps_message_md_until_a_later_send_reaps_it_after_the_host_can_no_longer_read_it()
    {
        var parent = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Task<JsonElement> Host(string op, object? data, bool answer) => op == Ops.Hello ? Task.FromResult(JsonSerializer.SerializeToElement(new { capabilities = Files }))
                : op == FleetList.FindOp ? Task.FromResult(Found())
                : answer ? Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D")), ProtocolJson.Options))
                : throw new TimeoutException();
            var (reply, _) = await SendCommands.ExecuteAsync(new(null, null, "0123456789abcdef", new string('y', 5000)), "unused", "default", null,
                (op, data) => Host(op, data, false), TextWriter.Null, spillParent: parent);
            Assert.Equal("unconfirmed", reply.Outcome);
            var kept = Assert.Single(Directory.GetDirectories(parent));
            Assert.True(File.Exists(Path.Combine(kept, SendCommands.LongMessage.Name)));
            var stale = Directory.CreateDirectory(Path.Combine(parent, "agent-bridge-send-" + Guid.NewGuid().ToString("N"))).FullName;
            Directory.SetLastWriteTimeUtc(stale, DateTime.UtcNow - SendCommands.Spill.ReapAfter - TimeSpan.FromMinutes(1));
            (reply, _) = await SendCommands.ExecuteAsync(new(null, null, "0123456789abcdef", new string('y', 5000)), "unused", "default", null,
                (op, data) => Host(op, data, true), TextWriter.Null, spillParent: parent);
            Assert.Equal("delivered", reply.Outcome);
            Assert.Equal([kept], Directory.GetDirectories(parent));
        }
        finally { Directory.Delete(parent, true); }
    }

    [Fact]
    public async Task Saving_a_long_send_sweeps_week_old_files_and_keeps_its_own_even_when_nothing_was_sent()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-" + Guid.NewGuid().ToString("N"));
        var saved = Path.Combine(root, LongMessages.Folder);
        Directory.CreateDirectory(saved);
        var old = Path.Combine(saved, "old.md");
        await File.WriteAllTextAsync(old, "old");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow - LongMessages.Keep - TimeSpan.FromHours(1));
        try
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            Assert.Equal(1, await SendCommands.RunAsync(Normal[..^2].Concat(["--text=" + new string('x', 5000)]).ToArray(), root, output, error, "fixture-only", (op, _) =>
                Task.FromResult(op == Ops.Hello ? JsonSerializer.SerializeToElement(new { machine = new { id = new string('3', 32) }, capabilities = Files })
                    : op == LiteAgentSend.Op ? JsonSerializer.SerializeToElement(new LiteSendReply("undeliverable", null, Guid.NewGuid().ToString("D")), ProtocolJson.Options)
                    : JsonSerializer.SerializeToElement(new { }))));
            Assert.False(File.Exists(old));
            Assert.Single(Directory.GetFiles(saved));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task A_repeated_long_send_carries_the_same_note_and_one_file()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-" + Guid.NewGuid().ToString("N"));
        var request = Guid.NewGuid().ToString("D");
        var notes = new List<string>();
        try
        {
            for (var i = 0; i < 2; i++)
            {
                using var output = new StringWriter();
                using var error = new StringWriter();
                Assert.Equal(0, await SendCommands.RunAsync(Normal[..^2].Concat(["--request-id", request, "--text=" + new string('x', 5000)]).ToArray(), root, output, error, "fixture-only", (op, data) =>
                {
                    if (op == Ops.Hello) { return Task.FromResult(JsonSerializer.SerializeToElement(new { machine = new { id = new string('3', 32) }, capabilities = Files })); }
                    if (op != LiteAgentSend.Op) { return Task.FromResult(JsonSerializer.SerializeToElement(new { })); }
                    notes.Add(JsonSerializer.SerializeToElement(data, ProtocolJson.Options).GetProperty("text").GetString()!);
                    return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("delivered", null, request), ProtocolJson.Options));
                }));
            }
            Assert.Equal(notes[0], notes[1]);
            Assert.Single(Directory.GetFiles(Path.Combine(root, LongMessages.Folder)));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void A_path_delivery_would_normalize_goes_as_its_file_uri()
    {
        var plain = Path.Combine(Path.GetTempPath(), "a.md");
        Assert.Contains(plain, LongMessages.Note(plain, 5000));
        var spaced = Path.Combine(Path.GetTempPath(), "two  spaces", "a.md");
        var note = LongMessages.Note(spaced, 5000);
        Assert.DoesNotContain(spaced, note);
        Assert.Contains(new Uri(spaced).AbsoluteUri, note);
        Assert.Equal(note, DeliveryEnvelope.NormalizeBody(note));
        var marked = Path.Combine(Path.GetTempPath(), "Jane [ab:Work", "a.md");
        var markedNote = LongMessages.Note(marked, 5000);
        Assert.DoesNotContain(marked, markedNote);
        Assert.Equal(markedNote, DeliveryEnvelope.NormalizeBody(markedNote));
        Assert.Equal(marked, new Uri(markedNote.Split(" in ")[1].Split(". Read")[0]).LocalPath);
        if (OperatingSystem.IsWindows())
        {
            Assert.Throws<IOException>(() => LongMessages.Note(@"\\ｓｅｒｖｅｒ\share\long-messages\a.md", 5000));
            Assert.Throws<IOException>(() => LongMessages.Note(@"\\?\C:\Users\Jane  Doe\long-messages\a.md", 5000));
            // The URI lowercases a UNC host; on Windows that names the same file, so it is not refused.
            Assert.Contains("file://server/share/Jane%20%20Doe/", LongMessages.Note(@"\\SERVER\share\Jane  Doe\a.md", 5000));
        }
    }
    [Fact]
    public async Task Reading_long_input_stops_one_character_past_the_cap()
    {
        Assert.Equal(11, (await LongMessages.ReadAsync(new StringReader(new string('x', 50)), 10)).Length);
        Assert.Equal("short", await LongMessages.ReadAsync(new StringReader("short"), 10));
    }
    [Theory]
    [InlineData('x', 4097, null, "credentialMissing")]
    [InlineData(' ', 4097, "fixture-only", "invalidArgument")]
    [InlineData('\0', 4097, "fixture-only", "invalidArgument")]
    [InlineData(' ', 4096, "fixture-only", "invalidArgument")]
    [InlineData('\0', 4096, "fixture-only", "invalidArgument")]
    [InlineData('x', 4096, null, "credentialMissing")]
    public async Task Text_length_never_weakens_blank_control_or_credential_checks(char fill, int length, string? token, string code)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(["send", "--session-id", "0123456789abcdef", "--text=" + new string(fill, length)],
            "unused", output, error, token, (_, _) => throw new Xunit.Sdk.XunitException("must not connect")));
        Assert.Equal(code, SingleReply(output).GetProperty("code").GetString());
    }

    static string LookupRefusal(string id = "0123456789abcdef") =>
        $"refused: fleet.find sessionId {JsonSerializer.Serialize(id)} is unknown, stale or offline";

    [Theory]
    [InlineData("lookupUnavailable")]
    [InlineData("registryIncomplete")]
    public async Task A_host_lookup_failure_keeps_its_distinct_code_without_sending(string code)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(ById, "unused", output, error, "fixture-token", (op, _) =>
            op == FleetList.FindOp ? throw new HostErrorException("refused: " + code) : Task.FromResult(Found()),
            new StringReader("private-message")));
        Assert.Equal(code, SingleReply(output).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("0123456789abcdef", "delivered", "acknowledged", 0, true)]
    [InlineData("0123456789abcdef", "delivered", "acknowledged", 0, false)]
    [InlineData("agent_bridge_0123456789abcdef", "queued", "queued", 6, true)]
    [InlineData("01234567-89ab-cdef-0123-456789abcdef", "pending", "queued", 6, true)]
    [InlineData("0123456789abcdef", "unconfirmed", "unconfirmed", 2, true)]
    [InlineData("0123456789abcdef", "discarded", "unconfirmed", 2, true)]
    [InlineData("0123456789abcdef", "lost", "unconfirmed", 2, true)]
    [InlineData("0123456789abcdef", "future", "unconfirmed", 2, true)]
    [InlineData("0123456789abcdef", "refused", "refused", 1, true)]
    [InlineData("0123456789abcdef", "off", "refused", 1, true)]
    [InlineData("0123456789abcdef", "undeliverable", "refused", 1, true)]
    public async Task A_transient_lookup_retries_the_same_selector_then_sends_only_once(string id, string outcome, string reported, int exit, bool pinned)
    {
        var calls = new List<string>();
        var finds = 0;
        var delays = 0;
        var machine = new string('3', 32);
        var args = new[] { "send", "--session-id", id, "--text", "hello" };
        if (pinned) { args = args.Concat(["--machine", machine]).ToArray(); }
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(exit, await SendCommands.RunAsync(args,
            "unused", output, error, "fixture-only", (op, data) =>
            {
                calls.Add(op);
                var json = JsonSerializer.SerializeToElement(data, ProtocolJson.Options);
                if (op == "fleet.find")
                {
                    Assert.Equal(id, json.GetProperty("sessionId").GetString());
                    Assert.Equal(pinned ? machine : null, json.TryGetProperty("machine", out var pin) ? pin.GetString() : null);
                    if (++finds == 1)
                    {
                        Assert.False(json.TryGetProperty("fresh", out _));
                        throw new HostErrorException(LookupRefusal(id));
                    }
                    Assert.True(json.GetProperty("fresh").GetBoolean());
                    return Task.FromResult(Found(sessionId: id.Length == 36 ? id : null));
                }
                if (op == LiteAgentSend.Op)
                {
                    Assert.Equal(machine, json.GetProperty("machine").GetString());
                    Assert.Equal("agent_bridge_0123456789abcdef", json.GetProperty("session").GetString());
                    // #7151: the checked full id travels beside the node, so a held agent's session still resolves at the receiver.
                    Assert.Equal(FleetSessionId.IsCanonical(id) ? id : null, json.TryGetProperty("sessionId", out var full) && full.ValueKind == JsonValueKind.String ? full.GetString() : null);
                    Assert.Equal("hello", json.GetProperty("text").GetString());
                    if (outcome == "lost") { throw new IOException("private transport detail"); }
                }
                return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply(outcome, "public-code",
                    outcome == "off" ? "" : Guid.NewGuid().ToString("D")), ProtocolJson.Options));
            }, lookupRetryDelay: delay =>
            {
                Assert.Equal(TimeSpan.FromSeconds(1), delay);
                delays++;
                return Task.CompletedTask;
            }));
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, "fleet.find", "fleet.find", "fleet.find", LiteAgentSend.Op }, calls);
        Assert.Equal(1, delays);
        var reply = SingleReply(output);
        Assert.Equal(reported, reply.GetProperty("outcome").GetString());
        Assert.DoesNotContain("private transport detail", output + error.ToString());
        if (outcome == "discarded") { Assert.False(reply.TryGetProperty("code", out var code) && code.ValueKind != JsonValueKind.Null); }
    }

    [Theory]
    [InlineData("lookup", "lookupUnavailable")]
    [InlineData("publication", "registryIncomplete")]
    [InlineData("credential", "expired credential")]
    [InlineData("off", "off")]
    [InlineData("audit", "auditUnwritable")]
    [InlineData("timeout", "TimeoutException")]
    public async Task A_second_lookup_failure_is_final_and_names_a_content_free_reason(string failure, string reason)
    {
        var calls = new List<string>();
        var finds = 0;
        var delays = 0;
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(ById, "unused", output, error, "fixture-only", (op, _) =>
        {
            calls.Add(op);
            Assert.NotEqual(LiteAgentSend.Op, op);
            if (op != "fleet.find") { return Task.FromResult(Found()); }
            if (++finds == 1) { throw new HostErrorException(LookupRefusal()); }
            throw failure switch
            {
                "lookup" => new HostErrorException(LookupRefusal()),
                "publication" => new HostErrorException("refused: local fleet registry update is still being published"),
                "credential" => new HostErrorException("refused: expired credential"),
                "off" => new HostErrorException("refused: off: own-account messaging is off or killed"),
                "audit" => new HostErrorException("refused: auditUnwritable"),
                _ => new TimeoutException("private transport detail"),
            };
        }, new StringReader("hello"), lookupRetryDelay: _ => { delays++; return Task.CompletedTask; }));
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, "fleet.find", "fleet.find" }, calls);
        Assert.Equal(1, delays);
        var reply = SingleReply(output);
        Assert.Equal("refused", reply.GetProperty("outcome").GetString());
        Assert.Equal(failure is "lookup" or "publication" ? reason : "notSent", reply.GetProperty("code").GetString());
        Assert.Equal("", reply.GetProperty("request").GetString());
        Assert.Contains(reason, error.ToString());
        Assert.DoesNotContain("0123456789abcdef", output + error.ToString());
        Assert.DoesNotContain("private transport detail", output + error.ToString());
    }

    [Theory]
    [InlineData("machine", "44444444444444444444444444444444")]
    [InlineData("node", "agent_bridge_fedcba9876543210")]
    [InlineData("sessionId", "01234567-89ab-cdef-0123-456789abcdee")]
    [InlineData("trust", "unverified")]
    [InlineData("state", "dead")]
    [InlineData("online", false)]
    public async Task The_retry_revalidates_the_exact_id_pin_liveness_and_trust(string field, object value)
    {
        const string id = "01234567-89ab-cdef-0123-456789abcdef";
        var finds = 0;
        var found = Found(sessionId: id).Deserialize<Dictionary<string, JsonElement>>()!;
        var row = found["session"].Deserialize<Dictionary<string, JsonElement>>()!;
        row[field] = JsonSerializer.SerializeToElement(value);
        found["session"] = JsonSerializer.SerializeToElement(row);
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(["send", "--session-id", id, "--machine", new string('3', 32), "--text", "hello"],
            "unused", output, error, "fixture-only", (op, _) =>
            {
                Assert.NotEqual(LiteAgentSend.Op, op);
                if (op == "fleet.find" && ++finds == 1) { throw new HostErrorException(LookupRefusal(id)); }
                return Task.FromResult(JsonSerializer.SerializeToElement(found));
            }, lookupRetryDelay: _ => Task.CompletedTask));
        Assert.Equal(2, finds);
        Assert.Equal("refused", SingleReply(output).GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData("hello", "exact")]
    [InlineData("agent.hello", "exact")]
    [InlineData("agent.send", "exact")]
    [InlineData("fleet.find", "near")]
    [InlineData("fleet.find", "wrongId")]
    [InlineData("fleet.find", "io")]
    [InlineData("fleet.find", "invalidOperation")]
    [InlineData("fleet.find", "credential")]
    [InlineData("fleet.find", "publication")]
    [InlineData("fleet.find", "unverified")]
    [InlineData("fleet.find", "incomplete")]
    [InlineData("fleet.find", "ambiguous")]
    [InlineData("fleet.find", "offline")]
    [InlineData("fleet.find", "notFound")]
    public async Task Other_stages_errors_and_structured_refusals_never_trigger_a_lookup_retry(string stage, string failure)
    {
        var calls = new List<string>();
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(stage == LiteAgentSend.Op ? 2 : 1, await SendCommands.RunAsync(ById, "unused", output, error, "fixture-only", (op, _) =>
        {
            calls.Add(op);
            if (op != stage) { return Task.FromResult(Found()); }
            if (failure is "unverified" or "incomplete" or "ambiguous" or "offline" or "notFound")
            { return Task.FromResult(JsonSerializer.SerializeToElement(new { result = failure })); }
            throw failure switch
            {
                "io" => new IOException(LookupRefusal()),
                "invalidOperation" => new InvalidOperationException(LookupRefusal()),
                "near" => new HostErrorException(LookupRefusal() + "!"),
                "wrongId" => new HostErrorException(LookupRefusal("fedcba9876543210")),
                "credential" => new HostErrorException("refused: expired credential"),
                "publication" => new HostErrorException("refused: local fleet registry update is still being published"),
                _ => new HostErrorException(LookupRefusal()),
            };
        }, new StringReader("hello"), lookupRetryDelay: _ => throw new Xunit.Sdk.XunitException("must not delay")));
        Assert.True(calls.Count(op => op == "fleet.find") <= (stage == LiteAgentSend.Op ? 2 : 1));
        Assert.Equal(stage == LiteAgentSend.Op ? 1 : 0, calls.Count(op => op == LiteAgentSend.Op));
        Assert.Equal(stage == LiteAgentSend.Op ? "unconfirmed" : "refused", SingleReply(output).GetProperty("outcome").GetString());
    }

    // #5412: a busy refusal the host vouches typed nothing (nothingSent) is retried at most three times, 30, 90 and 180 s apart,
    // keeping the first send time. Any other busy may follow typed keys, so it is never retried (#6036, exactly-once).
    static readonly (string, string?, bool?) Vouched = ("refused", "busy", true);

    static Task<(int Exit, List<JsonElement> Sends, List<TimeSpan> Delays, JsonElement Reply, string Error)> Busy(
        params (string Outcome, string? Code)[] replies) => Busy(replies.Select(r => (r.Outcome, r.Code, (bool?)null)).ToArray());

    static async Task<(int Exit, List<JsonElement> Sends, List<TimeSpan> Delays, JsonElement Reply, string Error)> Busy(
        params (string Outcome, string? Code, bool? NothingSent)[] replies)
    {
        var sends = new List<JsonElement>();
        var delays = new List<TimeSpan>();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await SendCommands.RunAsync(Normal, "unused", output, error, "fixture-only", (op, data) =>
        {
            if (op != LiteAgentSend.Op) { return Task.FromResult(Found()); }
            sends.Add(JsonSerializer.SerializeToElement(data, ProtocolJson.Options));
            var (outcome, code, nothingSent) = replies[sends.Count - 1];
            if (outcome == "lost") { throw new IOException("private transport detail"); }
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply(outcome, code, $"00000000-0000-0000-0000-00000000000{sends.Count}", NothingSent: nothingSent), ProtocolJson.Options));
        }, busyRetryDelay: delay => { delays.Add(delay); return Task.CompletedTask; });
        return (exit, sends, delays, SingleReply(output), error.ToString());
    }

    [Theory]
    [InlineData(1, "delivered", null, 0)]
    [InlineData(2, "queued", null, 6)]
    [InlineData(3, "refused", "rate", 1)]
    [InlineData(2, "lost", null, 2)]
    public async Task Vouched_busy_refusals_retry_with_the_first_send_time_until_another_outcome(int busy, string outcome, string? code, int exit)
    {
        var replies = Enumerable.Repeat(Vouched, busy).Append((outcome, code, (bool?)null)).ToArray();
        var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var run = await Busy(replies);
        Assert.Equal(exit, run.Exit);
        Assert.Equal(busy + 1, run.Sends.Count);
        Assert.Equal(new[] { 30, 90, 180 }.Take(busy).Select(s => TimeSpan.FromSeconds(s)), run.Delays);
        Assert.False(run.Sends[0].TryGetProperty("sentAt", out _));
        var first = run.Sends[1].GetProperty("sentAt").GetInt64();
        Assert.InRange(first, before, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Assert.All(run.Sends.Skip(1), s => Assert.Equal(first, s.GetProperty("sentAt").GetInt64()));
        Assert.All(run.Sends, s => Assert.Equal("hello", s.GetProperty("text").GetString()));
        Assert.Equal(outcome switch { "lost" => "unconfirmed", "delivered" => "acknowledged", _ => outcome }, run.Reply.GetProperty("outcome").GetString());
        Assert.DoesNotContain("private transport detail", run.Error);
    }

    // A retry can follow minutes later: by session id it re-checks the exact execution first and never reaches a replacement.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_busy_retry_by_session_id_rechecks_the_target_and_never_reaches_a_replacement(bool resumed)
    {
        var finds = 0;
        var sends = 0;
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await SendCommands.RunAsync(ById, "unused", output, error, "fixture-only", (op, _) =>
        {
            if (op == "fleet.find") { return Task.FromResult(++finds > 2 && resumed ? With(Found(), "startedAt", "2026-12-07T10:00:05Z") : Found()); }
            if (op == LiteAgentSend.Op) { sends++; }
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply(sends == 1 ? "refused" : "delivered", sends == 1 ? "busy" : null,
                Guid.NewGuid().ToString("D"), NothingSent: sends == 1 ? true : null), ProtocolJson.Options));
        }, new StringReader("hello"), busyRetryDelay: _ => Task.CompletedTask);
        Assert.Equal(3, finds);
        Assert.Equal(resumed ? 1 : 0, exit);
        Assert.Equal(resumed ? 1 : 2, sends);
        Assert.Equal(resumed ? "targetChanged" : "acknowledged", SingleReply(output).GetProperty(resumed ? "code" : "outcome").GetString());
    }

    [Fact]
    public async Task Four_vouched_busy_refusals_end_as_busyExhausted_with_the_refused_exit()
    {
        var run = await Busy(Enumerable.Repeat(Vouched, 4).ToArray());
        Assert.Equal(1, run.Exit);
        Assert.Equal(4, run.Sends.Count);
        Assert.Equal(new[] { 30, 90, 180 }.Select(s => TimeSpan.FromSeconds(s)), run.Delays);
        Assert.Equal("refused", run.Reply.GetProperty("outcome").GetString());
        Assert.Equal("busyExhausted", run.Reply.GetProperty("code").GetString());
        Assert.Contains("busyExhausted", run.Error);
    }

    [Theory]
    [InlineData("lookupUnavailable", false)]
    [InlineData("registryIncomplete", false)]
    [InlineData("lookupUnavailable", true)]
    [InlineData("registryIncomplete", true)]
    public async Task A_vouched_busy_lookup_failure_is_not_sent_but_a_lost_retry_is_unconfirmed(string code, bool retrySent)
    {
        var finds = 0;
        var sends = 0;
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await SendCommands.RunAsync(ById, "unused", output, error, "fixture-only", (op, _) =>
        {
            if (op == FleetList.FindOp)
            {
                if (++finds == 3 && !retrySent) { throw new HostErrorException("refused: " + code); }
                return Task.FromResult(Found());
            }
            if (op != LiteAgentSend.Op) { return Task.FromResult(Found()); }
            if (++sends == 2) { throw new HostErrorException("refused: " + code); }
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("refused", "busy",
                Guid.NewGuid().ToString("D"), NothingSent: true), ProtocolJson.Options));
        }, new StringReader("hello"), busyRetryDelay: _ => Task.CompletedTask);
        var reply = SingleReply(output);
        Assert.Equal(retrySent ? 2 : 1, exit);
        Assert.Equal(3, finds);
        Assert.Equal(retrySent ? 2 : 1, sends);
        Assert.Equal(retrySent ? "unconfirmed" : "refused", reply.GetProperty("outcome").GetString());
        Assert.Equal(retrySent ? "unconfirmed" : code, reply.GetProperty("code").GetString());
        Assert.Equal(!retrySent, reply.TryGetProperty("nothingSent", out var nothing) && nothing.GetBoolean());
        Assert.Equal(retrySent, error.ToString().Contains("do not resend", StringComparison.Ordinal));
    }

    // #6036: LiteDeliver maps a refusal after MayHaveBeenSent keys to busy, and each agent.send gets a fresh request id the receiver
    // cannot deduplicate, so resending would type the text again. Without nothingSent it is unconfirmed under its own id.
    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task A_busy_refusal_without_nothingSent_is_not_retried_and_reports_unconfirmed(bool? nothingSent)
    {
        var run = await Busy(("refused", "busy", nothingSent));
        Assert.Equal(2, run.Exit);
        Assert.Single(run.Sends);
        Assert.Empty(run.Delays);
        Assert.Equal("unconfirmed", run.Reply.GetProperty("outcome").GetString());
        Assert.Equal("busy", run.Reply.GetProperty("code").GetString());
        Assert.Equal("00000000-0000-0000-0000-000000000001", run.Reply.GetProperty("request").GetString());
        Assert.Contains("do not resend", run.Error);
    }

    [Fact]
    public async Task A_vouched_busy_retry_stops_at_a_busy_that_may_have_typed_and_never_retypes()
    {
        var run = await Busy(Vouched, ("refused", "busy", null), Vouched);
        Assert.Equal(2, run.Exit);
        Assert.Equal(2, run.Sends.Count);
        Assert.Equal([TimeSpan.FromSeconds(30)], run.Delays);
        Assert.Equal("unconfirmed", run.Reply.GetProperty("outcome").GetString());
        Assert.Equal("00000000-0000-0000-0000-000000000002", run.Reply.GetProperty("request").GetString());
    }

    [Theory]
    [InlineData("refused", "senderRate", 1)]
    [InlineData("refused", "rate", 1)]
    [InlineData("refused", "Busy", 1)]
    [InlineData("refused", "notReplyTarget", 1)]
    [InlineData("undeliverable", "busy", 1)]
    [InlineData("pending", "busy", 6)]
    [InlineData("queued", null, 6)]
    [InlineData("unconfirmed", "busy", 2)]
    public async Task Other_outcomes_are_never_retried(string outcome, string? code, int exit)
    {
        var run = await Busy((outcome, code));
        Assert.Equal(exit, run.Exit);
        Assert.Single(run.Sends);
        Assert.Empty(run.Delays);
    }
}
