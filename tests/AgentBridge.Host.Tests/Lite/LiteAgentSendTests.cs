using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

public sealed class LiteAgentSendTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "ablite-" + Guid.NewGuid().ToString("N")[..8]);
    static readonly DateTimeOffset Started = new(2026, 11, 7, 12, 0, 0, TimeSpan.Zero);
    readonly AgentCredentials store;
    readonly AgentAuditLog audit;
    readonly Sender sender = new();
    readonly Chan hello = new();

    public LiteAgentSendTests()
    {
        Directory.CreateDirectory(root);
        store = new AgentCredentials(root, "machine1");
        audit = new AgentAuditLog(root);
        var token = store.Mint("sess-1", "launch-1", 100, Started, AgentProtocol.ScopeRead, chain: ["agent:upstream/parent"]);
        store.Accept(hello, store.Check(token, new ProcessAncestry([new PeerProcess(100, Started, "agent.exe")], true)).Accepted!);
    }

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    Task<object?> Send(IProtocolChannel channel, string json) =>
        LiteAgentSend.HandleAsync(store, sender, channel, JsonDocument.Parse(json).RootElement, windows: true, appendAttempt: audit.Append);

    const string Sess = "agent_bridge_0123456789abcdef";
    const string Device = "33333333333333333333333333333333";
    const string Body = """{"machine":"33333333333333333333333333333333","session":"agent_bridge_0123456789abcdef","text":"hi"}""";

    [Theory]
    [InlineData(LiteKind.Delivered)]
    [InlineData(LiteKind.Refused)]
    [InlineData(LiteKind.Pending)]
    [InlineData(LiteKind.Queued)]
    [InlineData(LiteKind.Unconfirmed)]
    public async Task Only_a_delivered_sender_outcome_carries_time_in_the_pipe_reply(LiteKind kind)
    {
        sender.Next = sender.Next with { Kind = kind, At = Started };
        var reply = await Send(hello, Body);
        var json = JsonSerializer.SerializeToElement(reply, ProtocolJson.Options);
        Assert.Equal(kind == LiteKind.Delivered, json.TryGetProperty("at", out var at));
        if (kind == LiteKind.Delivered) { Assert.Equal(Started, at.GetDateTimeOffset()); }
    }

    // e-s (inbox-contract §7.2): only a send held pending host-updating carries its retryAfter onto the pipe.
    [Theory]
    [InlineData(LiteKind.Pending)]
    [InlineData(LiteKind.Delivered)]
    [InlineData(LiteKind.Refused)]
    [InlineData(LiteKind.Unconfirmed)]
    public async Task Only_a_pending_sender_outcome_carries_retry_after_in_the_pipe_reply(LiteKind kind)
    {
        sender.Next = sender.Next with { Kind = kind, Code = AgentLiteSender.HostUpdating, RetryAfter = 38 };
        var json = JsonSerializer.SerializeToElement(await Send(hello, Body), ProtocolJson.Options);
        Assert.Equal(kind == LiteKind.Pending, json.TryGetProperty("retryAfter", out var seconds));
        if (kind == LiteKind.Pending) { Assert.Equal(38, seconds.GetInt32()); }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("42")]
    [InlineData("\"\"")]
    [InlineData("\"not-a-uuid\"")]
    [InlineData("\"ABCDEFAB-1234-4234-8234-ABCDEFABCDEF\"")]
    [InlineData("\"00000000-0000-0000-0000-000000000000\"")]
    public async Task An_invalid_optional_request_refuses_before_audit_or_sender(string request)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Send(hello, Body[..^1] + $",\"request\":{request}}}"));
        Assert.Empty(sender.Calls);
        Assert.False(Directory.Exists(Path.Combine(root, AgentAuditLog.FolderName)));
    }

    // #6399: a sender custody refusal is made before anything leaves, so every agent.send reply vouches nothingSent, not only expects-reply ones.
    [Theory]
    [InlineData(LiteSenderOutbox.Full, true)]
    [InlineData(LiteSenderOutbox.Unwritable, true)]
    [InlineData(LiteSenderOutbox.Reused, true)]
    [InlineData("credential", false)]
    public async Task A_custody_refusal_says_nothing_was_sent_in_the_pipe_reply_without_expects_reply(string code, bool vouched)
    {
        sender.Next = new(LiteKind.Refused, code, "r") { NothingSent = true };
        var json = JsonSerializer.SerializeToElement(await Send(hello, Body), ProtocolJson.Options);
        Assert.Equal(("refused", code), (json.GetProperty("outcome").GetString(), json.GetProperty("code").GetString()));
        Assert.Equal(vouched, json.TryGetProperty("nothingSent", out var n) && n.GetBoolean());
    }

    // R2b (#6866): a role send's seat reaches the sender with the input; roleId and epoch go together or not at all.
    [Fact]
    public async Task A_role_seat_reaches_the_sender_with_the_input()
    {
        const string roleId = "0f3c2a1b-4d5e-4f60-8a7b-9c8d7e6f5a4b", holder = "01234567-89ab-cdef-0123-456789abcdef";
        await Send(hello, Body[..^1] + $",\"roleId\":\"{roleId}\",\"epoch\":5,\"sessionId\":\"{holder}\"}}");
        Assert.Equal(new RoleSeatPut(roleId, 5, holder), Assert.Single(sender.Calls).Input.Seat);
    }

    // #7151 review: the caller's checked full id for this node is the envelope's target, so a held agent's session still resolves at the
    // receiver (its node id never does); one for another node, or a seat-fenced send (the relay admits the holder's node), keeps the node.
    [Theory]
    [InlineData(",\"sessionId\":\"01234567-89ab-cdef-0123-456789abcdef\"", "01234567-89ab-cdef-0123-456789abcdef")]
    [InlineData(",\"sessionId\":\"fedcba98-7654-3210-fedc-ba9876543210\"", Sess)]
    [InlineData("", Sess)]
    [InlineData(",\"roleId\":\"0f3c2a1b-4d5e-4f60-8a7b-9c8d7e6f5a4b\",\"epoch\":5,\"sessionId\":\"01234567-89ab-cdef-0123-456789abcdef\"", Sess)]
    public async Task The_checked_full_session_id_is_the_target_unless_it_names_another_node_or_a_seat_fences_the_send(string extra, string target)
    {
        await Send(hello, Body[..^1] + extra + "}");
        Assert.Equal(target, Assert.Single(sender.Calls).Input.Session);
    }

    [Theory]
    [InlineData(",\"roleId\":\"0f3c2a1b-4d5e-4f60-8a7b-9c8d7e6f5a4b\"")]
    [InlineData(",\"epoch\":5")]
    [InlineData(",\"roleId\":\"0F3C2A1B-4D5E-4F60-8A7B-9C8D7E6F5A4B\",\"epoch\":5")]
    [InlineData(",\"roleId\":\"0f3c2a1b-4d5e-4f60-8a7b-9c8d7e6f5a4b\",\"epoch\":0")]
    [InlineData(",\"roleId\":\"chief\",\"epoch\":5")]
    [InlineData(",\"roleId\":\"0f3c2a1b-4d5e-4f60-8a7b-9c8d7e6f5a4b\",\"epoch\":5")]
    [InlineData(",\"roleId\":\"0f3c2a1b-4d5e-4f60-8a7b-9c8d7e6f5a4b\",\"epoch\":5,\"sessionId\":\"fedcba98-7654-3210-fedc-ba9876543210\"")]
    public async Task A_half_or_malformed_role_seat_refuses_before_audit_or_sender(string seat)
    {
        var refused = await Assert.ThrowsAsync<ArgumentException>(() => Send(hello, Body[..^1] + seat + "}"));
        Assert.StartsWith("refused: badRoleSeat", refused.Message);
        Assert.Empty(sender.Calls);
        Assert.False(Directory.Exists(Path.Combine(root, AgentAuditLog.FolderName)));
    }
    [Fact]
    public async Task The_optional_caller_id_survives_local_pipe_parsing()
    {
        const string request = "abcdefab-1234-4234-8234-abcdefabcdef";
        await Send(hello, Body[..^1] + $",\"request\":\"{request}\"}}");
        Assert.Equal(request, Assert.Single(sender.Calls).Input.Request);
    }

    [Fact]
    public async Task Reply_to_is_forwarded_only_for_the_authenticated_session_and_echoes_receiver_confirmation()
    {
        var marker = Guid.NewGuid();
        var caller = SessionCaller();
        sender.Next = sender.Next with { ReplyTo = marker };
        var reply = Assert.IsType<LiteSendReply>(await Send(caller, Body[..^1] + $",\"replyTo\":\"{marker:D}\"}}"));
        Assert.Equal(marker, Assert.Single(sender.Calls).Input.ReplyTo);
        Assert.Equal(marker, reply.ReplyTo);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("42")]
    [InlineData("\"00000000-0000-0000-0000-000000000000\"")]
    public async Task Malformed_reply_metadata_refuses_before_audit_or_delivery(string marker)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Send(SessionCaller(), Body[..^1] + $",\"replyTo\":{marker}}}"));
        Assert.Empty(sender.Calls);
        Assert.False(Directory.Exists(Path.Combine(root, AgentAuditLog.FolderName)));
    }

    [Fact]
    public async Task An_unwired_sender_reports_off_with_the_caller_id()
    {
        const string request = "abcdefab-1234-4234-8234-abcdefabcdef";
        var reply = Assert.IsType<LiteSendReply>(await LiteAgentSend.HandleAsync(store, null, hello,
            JsonDocument.Parse(Body[..^1] + $",\"request\":\"{request}\"}}").RootElement, windows: true, appendAttempt: audit.Append));
        Assert.Equal(("off", request), (reply.Outcome, reply.Request));
    }

    [Fact]
    public async Task Urgency_and_reason_reach_the_sender_without_changing_the_authenticated_caller()
    {
        await Send(hello, Body[..^1] + ",\"priority\":\"urgent\",\"reason\":\"release blocked\"}");
        var call = Assert.Single(sender.Calls);
        Assert.Equal("urgent", call.Input.Priority);
        Assert.Equal("release blocked", call.Input.Reason);
    }

    [Theory]
    [InlineData("\"urgent\"", "null")]
    [InlineData("\"urgent\"", "\" \"")]
    [InlineData("\"owner\"", "\"reason\"")]
    [InlineData("true", "\"reason\"")]
    [InlineData("\"urgent\"", "\"control\\nreason\"")]
    [InlineData("\"normal\"", "\"reason\"")]
    public async Task Invalid_priority_is_rejected_before_sender_or_audit(string priority, string reason)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Send(hello, Body[..^1] + $",\"priority\":{priority},\"reason\":{reason}}}"));
        Assert.Empty(sender.Calls);
        Assert.False(Directory.Exists(Path.Combine(root, AgentAuditLog.FolderName)));
    }

    // #4435: a tool that retries a busy send may pass the time of its first request. It is optional and only ever ordering and display:
    // a time more than two minutes ahead, over a day old or not whole Unix seconds is ignored (the send goes as if none was given), never trusted.
    [Fact]
    public async Task The_first_request_time_is_passed_on_when_in_bounds_and_ignored_otherwise()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var ok in new[] { now - 600, now + 60 })
        {
            await Send(hello, $$"""{"machine":"{{Device}}","session":"{{Sess}}","text":"hi","sentAt":{{ok}}}""");
            Assert.Equal(ok, sender.Calls[^1].Input.SentAt);
        }
        foreach (var bad in new[] { (now + 3600).ToString(), (now - 90_000).ToString(), "\"soon\"", "1.5", "null" })
        {
            await Send(hello, $$"""{"machine":"{{Device}}","session":"{{Sess}}","text":"hi","sentAt":{{bad}}}""");
            Assert.Null(sender.Calls[^1].Input.SentAt);
        }
        await Send(hello, Body);
        Assert.Null(sender.Calls[^1].Input.SentAt);
        Assert.Equal(8, sender.Calls.Count);
    }

    [Theory, InlineData("m2"), InlineData("m"), InlineData("33333333")]
    public async Task A_name_or_fragment_is_refused_with_its_id_before_audit_or_sender(string machine)
    {
        var refused = await Assert.ThrowsAsync<ArgumentException>(() => Send(hello,
            JsonSerializer.Serialize(new { machine, session = Sess, text = "hi" })));
        Assert.Contains("refused:", refused.Message);
        Assert.Contains(machine, refused.Message);
        Assert.Empty(sender.Calls);
        Assert.False(Directory.Exists(Path.Combine(root, AgentAuditLog.FolderName)));
    }

    [Fact]
    public async Task An_invalid_machine_diagnostic_is_escaped_bounded_and_keeps_the_unicode_boundary()
    {
        var prefix = "\n\u202e" + new string('x', 61);
        var machine = prefix + "\U0001F680" + new string('y', 100);
        var refused = await Assert.ThrowsAsync<ArgumentException>(() => Send(hello,
            JsonSerializer.Serialize(new { machine, session = Sess, text = "hi" })));
        Assert.Contains(JsonSerializer.Serialize(prefix + "..."), refused.Message);
        Assert.DoesNotContain("\n", refused.Message);
        Assert.Empty(sender.Calls);
        Assert.False(Directory.Exists(Path.Combine(root, AgentAuditLog.FolderName)));
    }

    JsonElement[] AuditLines() => Directory.GetFiles(Path.Combine(root, AgentAuditLog.FolderName), "agents-*.jsonl")
        .SelectMany(File.ReadAllLines).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).Where(line => line.TryGetProperty("action", out _)).ToArray();

    [Theory]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public async Task Transient_audit_open_failures_retry_before_sending_but_exhaustion_sends_nothing(int failures, bool succeeds)
    {
        var opens = 0;
        var logged = new List<string>();
        var retrying = new AgentAuditLog(root, log: logged.Add)
        {
            OpenAppendStream = (file, options) =>
            {
                if (++opens <= failures) { throw new IOException("fixture sharing violation", unchecked((int)0x80070020)); }
                return new FileStream(file, options);
            },
        };
        sender.BeforeSend = () => Assert.Single(AuditLines());
        var send = () => LiteAgentSend.HandleAsync(store, sender, hello, Json(), windows: true, appendAttempt: retrying.Append);
        if (succeeds)
        {
            Assert.Equal("delivered", Assert.IsType<LiteSendReply>(await send()).Outcome);
            Assert.Single(sender.Calls);
            Assert.Equal(new[] { "attempted", "delivered" }, AuditLines().Select(r => r.GetProperty("outcome").GetString()));
        }
        else
        {
            Assert.Contains("auditUnwritable", (await Assert.ThrowsAsync<InvalidOperationException>(send)).Message);
            Assert.Empty(sender.Calls);
            Assert.Empty(Directory.GetFiles(Path.Combine(root, AgentAuditLog.FolderName), "*.jsonl"));
        }
        Assert.Equal(succeeds ? 4 : 3, opens);
        Assert.Equal(failures, logged.Count(l => l.Contains("append open attempt", StringComparison.Ordinal)));
        Assert.All(logged.Where(l => l.Contains("IOException", StringComparison.Ordinal)), l =>
        {
            Assert.Contains("fixture sharing violation", l);
            Assert.Contains("0x80070020", l);
            Assert.DoesNotContain("\"hi\"", l);
        });
        if (!succeeds) { Assert.Contains(logged, l => l.Contains("could not write", StringComparison.Ordinal)); }
    }

    [Fact]
    public async Task A_send_writes_a_credential_attributed_attempt_before_delivery_without_the_message_text()
    {
        const string text = "private message that must not be logged \u00e9";
        sender.BeforeSend = () =>
        {
            Assert.True(Directory.Exists(Path.Combine(root, AgentAuditLog.FolderName)));
            Assert.Single(AuditLines());
        };
        var reply = Assert.IsType<LiteSendReply>(await Send(hello, JsonSerializer.Serialize(new
        {
            machine = Device, session = Sess, text, principal = "owner", chain = new[] { "owner" },
        })));

        Assert.Equal("delivered", reply.Outcome);
        Assert.Single(sender.Calls);
        var entries = AuditLines();
        Assert.Equal(2, entries.Length);
        var entry = entries[0];
        Assert.Equal("agent:machine1/sess-1", entry.GetProperty("principal").GetString());
        Assert.Equal("agent:upstream/parent", Assert.Single(entry.GetProperty("chain").EnumerateArray()).GetString());
        Assert.Equal("out", entry.GetProperty("direction").GetString());
        Assert.Equal("agent.send", entry.GetProperty("action").GetString());
        Assert.Equal($"{Device}/{Sess}", entry.GetProperty("target").GetString());
        Assert.Equal("attempted", entry.GetProperty("outcome").GetString());
        Assert.True(Guid.TryParse(entry.GetProperty("request").GetString(), out _));
        Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(text), entry.GetProperty("textLength").GetInt32());
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant(),
            entry.GetProperty("dataSha256").GetString());
        Assert.DoesNotContain(text, entry.GetRawText());
        Assert.DoesNotContain(text, entries[1].GetRawText());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task A_missing_false_or_throwing_append_refuses_the_send_and_delivers_nothing(bool wired, bool throws)
    {
        var calls = 0;
        bool Append(AgentAuditEntry attempt, string? text)
        {
            calls++;
            if (throws) { throw new IOException("private failure detail"); }
            return false;
        }
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LiteAgentSend.HandleAsync(store, sender, hello, Json(), windows: true, appendAttempt: wired ? Append : null));

        Assert.Equal("refused: auditUnwritable: the agent audit log could not be written; nothing was sent", refusal.Message);
        Assert.Equal(wired ? 1 : 0, calls);
        Assert.Empty(sender.Calls);
    }

    [Theory]
    [InlineData(LiteKind.Delivered)]
    [InlineData(LiteKind.Refused)]
    [InlineData(LiteKind.Undeliverable)]
    [InlineData(LiteKind.Unconfirmed)]
    [InlineData(LiteKind.Off)]
    public async Task Every_terminal_outcome_is_persisted_and_correlated_to_its_attempt(LiteKind kind)
    {
        sender.Next = new LiteOutcome(kind, "sender refusal", "relay-request");
        var reply = Assert.IsType<LiteSendReply>(await Send(hello, Body));
        Assert.Equal(kind.ToString().ToLowerInvariant(), reply.Outcome);
        var entries = AuditLines();
        Assert.Equal(2, entries.Length);
        Assert.Equal("attempted", entries[0].GetProperty("outcome").GetString());
        Assert.Equal(reply.Outcome, entries[1].GetProperty("outcome").GetString());
        foreach (var field in new[] { "request", "principal", "chain", "direction", "action", "target", "dataSha256", "textLength" })
        {
            Assert.Equal(entries[0].GetProperty(field).GetRawText(), entries[1].GetProperty(field).GetRawText());
        }
        Assert.NotEqual(reply.Request, entries[1].GetProperty("request").GetString());
        Assert.Equal("", entries[1].GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData(LiteKind.Delivered, false)]
    [InlineData(LiteKind.Delivered, true)]
    [InlineData(LiteKind.Refused, false)]
    [InlineData(LiteKind.Refused, true)]
    public async Task A_failed_terminal_append_surfaces_an_error_without_resending_or_claiming_nothing_was_sent(LiteKind kind, bool throws)
    {
        sender.Next = new LiteOutcome(kind, "private sender detail", "relay-request");
        var calls = 0;
        bool Append(AgentAuditEntry entry, string? text)
        {
            if (++calls == 1) { return audit.Append(entry, text); }
            if (throws) { throw new IOException("private failure detail"); }
            return false;
        }
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LiteAgentSend.HandleAsync(store, sender, hello, Json(), windows: true, appendAttempt: Append));

        Assert.Equal("refused: auditUnwritable: the terminal agent audit outcome could not be written; the message may have been sent", error.Message);
        Assert.Equal(2, calls);
        Assert.Single(sender.Calls);
        Assert.Equal("attempted", Assert.Single(AuditLines()).GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Sender_faults_and_cancellation_are_audited_before_rethrow_unless_the_terminal_write_fails(bool cancelled, bool? appendThrows)
    {
        var failure = new IOException("private sender failure");
        sender.Pending = cancelled ? Task.FromCanceled<LiteOutcome>(new CancellationToken(true)) : Task.FromException<LiteOutcome>(failure);
        var calls = 0;
        bool Append(AgentAuditEntry entry, string? text)
        {
            calls++;
            if (calls == 1 || appendThrows is null) { return audit.Append(entry, text); }
            if (appendThrows == true) { throw new IOException("private audit failure"); }
            return false;
        }
        var error = await Record.ExceptionAsync(() =>
            LiteAgentSend.HandleAsync(store, sender, hello, Json(), windows: true, appendAttempt: Append));

        Assert.Equal(2, calls);
        Assert.Single(sender.Calls);
        var entries = AuditLines();
        Assert.Equal("attempted", entries[0].GetProperty("outcome").GetString());
        if (appendThrows is not null)
        {
            Assert.Equal("refused: auditUnwritable: the terminal agent audit outcome could not be written; the message may have been sent",
                Assert.IsType<InvalidOperationException>(error).Message);
            Assert.Single(entries);
            return;
        }
        if (cancelled) { Assert.IsAssignableFrom<OperationCanceledException>(error); }
        else { Assert.Same(failure, error); }
        Assert.Equal(2, entries.Length);
        Assert.Equal("unconfirmed", entries[1].GetProperty("outcome").GetString());
        foreach (var field in new[] { "request", "principal", "chain", "direction", "action", "target", "dataSha256", "textLength" })
        {
            Assert.Equal(entries[0].GetProperty(field).GetRawText(), entries[1].GetProperty(field).GetRawText());
        }
        Assert.Equal("", entries[1].GetProperty("reason").GetString());
        Assert.DoesNotContain("private", entries[1].GetRawText());
    }

    [Fact]
    public async Task Send_before_hello_is_refused_and_nothing_is_sent()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Send(new Chan(), Body));
        Assert.Empty(sender.Calls);
        Assert.False(Directory.Exists(Path.Combine(root, AgentAuditLog.FolderName)));
    }

    [Fact]
    public async Task A_principal_in_the_body_is_ignored_and_the_credential_is_the_sender()
    {
        await Send(hello, """{"machine":"33333333333333333333333333333333","session":"agent_bridge_0123456789abcdef","text":"hi","principal":"agent:other:sess-9","caller":{"session":"sess-9"}}""");
        var call = Assert.Single(sender.Calls);
        Assert.Equal("sess-1", call.Caller.Session);
        Assert.Equal(new LiteSendInput(Device, Sess, "hi"), call.Input);
    }

    [Theory]
    [InlineData(LiteKind.Delivered, null, "delivered")]
    [InlineData(LiteKind.Refused, "busy", "refused")]
    [InlineData(LiteKind.Undeliverable, null, "undeliverable")]
    [InlineData(LiteKind.Unconfirmed, null, "unconfirmed")]
    [InlineData(LiteKind.Off, null, "off")]
    public async Task Each_outcome_comes_back_with_its_code_and_request(LiteKind kind, string? code, string name)
    {
        sender.Next = new LiteOutcome(kind, code, "req1");
        var reply = Assert.IsType<LiteSendReply>(await Send(hello, Body));
        Assert.Equal(new LiteSendReply(name, code, "req1"), reply);
    }

    [Fact]
    public async Task Text_over_4096_characters_is_refused_before_the_sender_is_called()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Send(hello, JsonSerializer.Serialize(new { machine = Device, session = Sess, text = new string('x', 4097) })));
        Assert.Empty(sender.Calls);
        await Send(hello, JsonSerializer.Serialize(new { machine = Device, session = Sess, text = new string('x', 4096) }));
        Assert.Single(sender.Calls);
    }

    [Theory]
    [InlineData("""{"session":"agent_bridge_0123456789abcdef","text":"hi"}""")]
    [InlineData("""{"machine":"","session":"agent_bridge_0123456789abcdef","text":"hi"}""")]
    [InlineData("""{"machine":5,"session":"agent_bridge_0123456789abcdef","text":"hi"}""")]
    [InlineData("""{"machine":"bad name","session":"agent_bridge_0123456789abcdef","text":"hi"}""")]
    [InlineData("""{"machine":"33333333333333333333333333333333","text":"hi"}""")]
    [InlineData("""{"machine":"33333333333333333333333333333333","session":"","text":"hi"}""")]
    [InlineData("""{"machine":"33333333333333333333333333333333","session":7,"text":"hi"}""")]
    [InlineData("""{"machine":"33333333333333333333333333333333","session":"s2","text":"hi"}""")]
    [InlineData("""{"machine":"33333333333333333333333333333333","session":"agent_bridge_0123456789ABCDEF","text":"hi"}""")]
    [InlineData("""{"machine":"33333333333333333333333333333333","session":"agent_bridge_0123456789abcdef\n","text":"hi"}""")]
    [InlineData("""{"machine":"33333333333333333333333333333333","session":"agent_bridge_0123456789abcde","text":"hi"}""")]
    [InlineData("""{"machine":"33333333333333333333333333333333","session":"agent_bridge_0123456789abcdef"}""")]
    [InlineData("""{"machine":"33333333333333333333333333333333","session":"agent_bridge_0123456789abcdef","text":""}""")]
    [InlineData("""{"machine":"33333333333333333333333333333333","session":"agent_bridge_0123456789abcdef","text":null}""")]
    [InlineData("""{"machine":"33333333333333333333333333333333","session":"agent_bridge_0123456789abcdef","text":4}""")]
    [InlineData("""{"machine":"33333333333333333333333333333333","session":"agent_bridge_0123456789abcdef","text":"  \n "}""")]
    [InlineData("""{"machine":"33333333333333333333333333333333","session":"agent_bridge_0123456789abcdef","text":"a\u001b[31m"}""")]
    [InlineData("""{"machine":"33333333333333333333333333333333","session":"agent_bridge_0123456789abcdef","text":"a\u0007b"}""")]
    [InlineData("""{"machine":"33333333333333333333333333333333","session":"agent_bridge_0123456789abcdef","text":"a\u0000b"}""")]
    [InlineData("[1]")]
    public async Task A_bad_request_is_refused_before_the_sender_runs(string json)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Send(hello, json));
        Assert.Empty(sender.Calls);
        Assert.False(Directory.Exists(Path.Combine(root, AgentAuditLog.FolderName)));
    }

    [Fact]
    public async Task Tab_CR_and_LF_are_allowed_in_text()
    {
        await Send(hello, """{"machine":"33333333333333333333333333333333","session":"agent_bridge_0123456789abcdef","text":"a\tb\r\nc"}""");
        Assert.Single(sender.Calls);
    }

    [Fact]
    public async Task An_unwired_sender_answers_off()
    {
        var reply = Assert.IsType<LiteSendReply>(await LiteAgentSend.HandleAsync(store, null, hello, JsonDocument.Parse(Body).RootElement, windows: true, appendAttempt: audit.Append));
        Assert.Equal("off", reply.Outcome);
    }

    static JsonElement Json() => JsonDocument.Parse(Body).RootElement;

    [Fact]
    public async Task Through_the_local_api_a_non_agent_channel_and_a_host_without_credentials_are_refused()
    {
        var withCreds = LocalApi.Handler(null!, null!, null!, null, null, store, sender);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => withCreds(new Chan(), LiteAgentSend.Op, Json()));
        Assert.StartsWith("refused:", refused.Message);
        var bare = LocalApi.Handler(null!, null!, null!);
        await Assert.ThrowsAsync<InvalidOperationException>(() => bare(hello, LiteAgentSend.Op, Json()));
        Assert.Empty(sender.Calls);
    }

    [Fact]
    public async Task Through_the_local_api_an_agent_connection_reaches_the_sender_or_the_off_stub()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var wired = LocalApi.Handler(null!, null!, null!, null, null, store, sender, audit: audit);
        Assert.Equal("delivered", Assert.IsType<LiteSendReply>(await wired(hello, LiteAgentSend.Op, Json())).Outcome);
        var unwired = LocalApi.Handler(null!, null!, null!, null, null, store, null, audit: audit);
        Assert.Equal("off", Assert.IsType<LiteSendReply>(await unwired(hello, LiteAgentSend.Op, Json())).Outcome);
        Assert.Equal(4, AuditLines().Length);
    }

    [Fact]
    public async Task Through_the_local_api_a_failed_append_refuses_before_the_sender_runs()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var handler = LocalApi.Handler(null!, null!, null!, credentials: store, lite: sender, audit: new AgentAuditLog(root, maxBytes: 0));
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => handler(hello, LiteAgentSend.Op, Json()));
        Assert.Equal("refused: auditUnwritable: the agent audit log could not be written; nothing was sent", refusal.Message);
        Assert.Empty(sender.Calls);
        Assert.Empty(AuditLines());
    }

    // S12b (#5658): --expects-reply writes the S12a marker before the sender runs and reports its id. A send proven not to have
    // left (off, undeliverable, a local refusal) withdraws it; anything that may have been sent keeps it, across a host restart.
    const string Caller = "11111111-2222-4333-8444-555555555555", Addressee = "01234567-89ab-cdef-0123-456789abcdef";
    static readonly string Account = new('a', 32);
    static readonly string Expects = $$"""{"machine":"{{Device}}","session":"{{Sess}}","text":"hi","expectsReply":true,"sessionId":"{{Addressee}}"}""";

    Chan SessionCaller()
    {
        var chan = new Chan();
        var token = store.Mint(Caller, "launch-2", 100, Started, AgentProtocol.ScopeRead);
        store.Accept(chan, store.Check(token, new ProcessAncestry([new PeerProcess(100, Started, "agent.exe")], true)).Accepted!);
        return chan;
    }

    Task<object?> Expect(IProtocolChannel channel, ReplyMarkers? markers, string json = "") =>
        LiteAgentSend.HandleAsync(store, sender, channel, JsonDocument.Parse(json == "" ? Expects : json).RootElement, windows: true, appendAttempt: audit.Append, replies: markers);

    string[] MarkersOnDisk()
    {
        var path = Path.Combine(root, "reply-expectations", "markers.json");
        return !File.Exists(path) ? [] : [.. JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("entries").EnumerateArray()
            .Select(e => e.GetProperty("marker").GetProperty("correlation").GetString()!)];
    }

    [Theory]
    [InlineData(LiteKind.Delivered, true)]
    [InlineData(LiteKind.Queued, true)]
    [InlineData(LiteKind.Pending, true)]
    [InlineData(LiteKind.Unconfirmed, true)]
    [InlineData(LiteKind.Refused, false)]
    [InlineData(LiteKind.Off, false)]
    [InlineData(LiteKind.Undeliverable, false)]
    public async Task Expects_reply_writes_the_marker_before_sending_and_only_a_proven_not_sent_outcome_withdraws_it(LiteKind kind, bool kept)
    {
        var caller = SessionCaller();
        string[] before = [];
        sender.Next = new(kind, null, "r") { NothingSent = kind == LiteKind.Refused };
        sender.BeforeSend = () => before = MarkersOnDisk();
        using (var markers = new ReplyMarkers(root, () => Account))
        {
            var reply = Assert.IsType<LiteSendReply>(await Expect(caller, markers));
            Assert.Equal(kind.ToString().ToLowerInvariant(), reply.Outcome);
            var written = Assert.Single(before);
            Assert.Equal(kept ? Guid.Parse(written) : null, reply.Correlation);
            Assert.Equal(kind == LiteKind.Refused ? true : null, reply.NothingSent);
        }
        using var restarted = new AgentBridge.Host.Delivery.ReplyExpectations(root, TimeProvider.System);
        if (!kept) { Assert.Empty(restarted.All()); return; }
        var marker = Assert.Single(restarted.All());
        Assert.Equal(Guid.Parse(Assert.Single(before)), marker.Correlation);
        Assert.Equal((Account, Caller, Device, Addressee), (marker.Account, marker.Sender, marker.AddresseeMachine, marker.Addressee));
        Assert.Equal(new AgentBridge.Host.Core.SessionProcess(100, Started), marker.Incarnation);
    }

    [Fact]
    public async Task Expects_reply_keeps_the_marker_when_the_sender_fails_and_the_send_may_have_left()
    {
        var caller = SessionCaller();
        sender.Pending = Task.FromException<LiteOutcome>(new IOException("channel lost"));
        using var markers = new ReplyMarkers(root, () => Account);
        await Assert.ThrowsAsync<IOException>(() => Expect(caller, markers));
        Assert.Single(MarkersOnDisk());
    }

    // #6430: expects-reply sends whose replies arrive settle through the production wrapper, so the bounded file never refuses.
    [Fact]
    public async Task Many_expects_reply_sends_that_complete_settle_and_the_marker_file_never_reaches_its_cap()
    {
        var caller = SessionCaller();
        using var markers = new ReplyMarkers(root, () => Account) { MaxBytes = 2048 };
        for (var i = 0; i < 50; i++)
        {
            sender.Next = new(LiteKind.Delivered, null, "r" + i);
            var correlation = Assert.IsType<LiteSendReply>(await Expect(caller, markers)).Correlation!.Value;
            var reply = new AgentBridge.Host.Delivery.ReplyEvidence(Guid.NewGuid(), Account, Device, Addressee, Caller,
                new AgentBridge.Host.Core.SessionProcess(100, Started));
            Assert.False(markers.Observe(correlation, reply, SessionStatus.Working));
            Assert.True(markers.Delivered(correlation, reply));
            Assert.True(markers.Observe(correlation, reply, SessionStatus.Working));
        }
        Assert.Empty(MarkersOnDisk());
    }

    [Fact]
    public async Task Expects_reply_withdraws_a_not_sent_marker_even_when_the_terminal_audit_fails()
    {
        var caller = SessionCaller();
        sender.Next = new(LiteKind.Refused, "credential", "r") { NothingSent = true };
        var appends = 0;
        bool Append(AgentAuditEntry entry, string? text) => ++appends == 1;
        using var markers = new ReplyMarkers(root, () => Account);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LiteAgentSend.HandleAsync(store, sender, caller, JsonDocument.Parse(Expects).RootElement, windows: true, appendAttempt: Append, replies: markers));
        Assert.Empty(MarkersOnDisk());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("11234567-89ab-cdef-0123-456789abcdef")]
    [InlineData("01234567-89AB-CDEF-0123-456789ABCDEF")]
    [InlineData("noncanonical")]
    [InlineData("unwired")]
    [InlineData("account")]
    public async Task Expects_reply_without_a_bound_sender_addressee_and_store_sends_nothing_and_leaves_no_marker(string problem)
    {
        var caller = problem == "noncanonical" ? hello : SessionCaller();
        var json = problem switch
        {
            "missing" => Expects.Replace($",\"sessionId\":\"{Addressee}\"", ""),
            { Length: 36 } => Expects.Replace(Addressee, problem),
            _ => Expects,
        };
        using var markers = new ReplyMarkers(root, () => problem == "account" ? null : Account);
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => Expect(caller, problem == "unwired" ? null : markers, json));
        Assert.StartsWith("refused:", refused.Message);
        Assert.Empty(sender.Calls);
        Assert.Empty(MarkersOnDisk());
    }

    [AgentBridge.Transport.Tests.WindowsFact("agent.send is Windows-only")]
    public async Task Through_the_local_api_expects_reply_reaches_the_marker_store()
    {
        using var markers = new ReplyMarkers(root, () => Account);
        var handler = LocalApi.Handler(null!, null!, null!, credentials: store, lite: sender, audit: audit, replyMarkers: markers);
        var reply = Assert.IsType<LiteSendReply>(await handler(SessionCaller(), LiteAgentSend.Op, JsonDocument.Parse(Expects).RootElement));
        Assert.Equal(reply.Correlation?.ToString("D"), Assert.Single(MarkersOnDisk()));
    }

    // A receiver can refuse after keys may have been typed: deliveryFailed after a fault, or a reply refused with MayHaveBeenSent,
    // which LiteDeliver reports as a plain busy/notReplyTarget. So every receiver refusal keeps the marker and reads unconfirmed.
    [Theory]
    [InlineData(LiteReceiver.DeliveryFailed)]
    [InlineData(LiteCodes.NotReplyTarget)]
    [InlineData(LiteCodes.Busy)]
    public async Task Expects_reply_keeps_the_marker_and_reports_unconfirmed_when_the_receiver_refuses(string code)
    {
        var caller = SessionCaller();
        sender.Next = new(LiteKind.Refused, code, "r");
        using var markers = new ReplyMarkers(root, () => Account);
        var reply = Assert.IsType<LiteSendReply>(await Expect(caller, markers));
        Assert.Equal(("unconfirmed", code), (reply.Outcome, reply.Code));
        Assert.Null(reply.NothingSent);
        Assert.Equal(Assert.Single(MarkersOnDisk()), reply.Correlation?.ToString("D"));
    }

    [Theory]
    [InlineData("\"true\"")]
    [InlineData("1")]
    [InlineData("null")]
    [InlineData("{}")]
    public async Task Expects_reply_that_is_not_a_boolean_is_refused_before_audit_or_sending(string value)
    {
        var caller = SessionCaller();
        using var markers = new ReplyMarkers(root, () => Account);
        var refused = await Assert.ThrowsAsync<ArgumentException>(() => Expect(caller, markers, Expects.Replace("\"expectsReply\":true", $"\"expectsReply\":{value}")));
        Assert.StartsWith("refused: badExpectsReply:", refused.Message);
        Assert.Empty(sender.Calls);
        Assert.False(Directory.Exists(Path.Combine(root, AgentAuditLog.FolderName)));
        Assert.Empty(MarkersOnDisk());
    }

    [Fact]
    public async Task Expects_reply_with_a_damaged_marker_file_is_refused_as_unwritable_and_leaves_the_file_alone()
    {
        var caller = SessionCaller();
        var path = Path.Combine(root, "reply-expectations", "markers.json");
        using (new AgentBridge.Host.Delivery.ReplyExpectations(root, TimeProvider.System)) { }
        byte[] damaged = "{\"version\":1,\"entries\":[{"u8.ToArray();
        File.WriteAllBytes(path, damaged);
        using var markers = new ReplyMarkers(root, () => Account);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Expect(caller, markers));
        Assert.StartsWith("refused: replyMarkerUnwritable:", refused.Message);
        Assert.Empty(sender.Calls);
        Assert.Equal(damaged, File.ReadAllBytes(path));
    }

    // u69 PR2b: a long send to another machine names the raw text file the CLI saved; the host checks it before anything is sent.
    string LongFolder => Path.Combine(root, LongMessages.Folder);
    Task<object?> SendLong(string json, bool folder = true) =>
        LiteAgentSend.HandleAsync(store, sender, hello, JsonDocument.Parse(json).RootElement, windows: true, appendAttempt: audit.Append, longMessages: folder ? LongFolder : null);
    static string LongBody(string name, int chars = 5000, bool withText = false) =>
        "{\"machine\":\"" + Device + "\",\"session\":\"" + Sess + "\"," + (withText ? "\"text\":\"hi\"," : "") + "\"longText\":{\"name\":\"" + name + "\",\"chars\":" + chars + "}}";

    [Fact]
    public async Task A_long_text_file_whose_name_and_size_check_out_goes_to_the_sender_with_a_short_description_as_its_text()
    {
        var text = new string('x', 4999) + "é";
        var saved = LongMessages.StageRaw(LongFolder, Device + "/" + Sess, text, DateTimeOffset.UtcNow);
        await SendLong(LongBody(Path.GetFileNameWithoutExtension(saved)));
        var input = Assert.Single(sender.Calls).Input;
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        Assert.Equal(new LiteLongText(saved, bytes.Length, AgentBridge.Roster.Codec.Base64Url(System.Security.Cryptography.SHA256.HashData(bytes)), 5000), input.LongText);
        Assert.Equal($"long text: 5000 characters, sha256 {Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes))}", input.Text);
        Assert.NotEmpty(AuditLines());

    }

    // #7568: a long send's refusal before its blob could be fetched vouches nothingSent on an ordinary send too; other refusals still do not.
    [Theory]
    [InlineData(AgentLiteSender.BlobUnavailable, true)]
    [InlineData(LiteReceiver.BlobMalformed, true)]
    [InlineData(AgentLiteSender.UpgradeRequired, true)]
    [InlineData(AgentLiteSender.LongTextChanged, true)]
    [InlineData("credential", false)]
    public async Task A_long_send_refused_before_its_blob_left_says_nothing_was_sent_without_expects_reply(string code, bool vouched)
    {
        var saved = LongMessages.StageRaw(LongFolder, Device + "/" + Sess, new string('x', 5000), DateTimeOffset.UtcNow);
        sender.Next = new(LiteKind.Refused, code, "r") { NothingSent = true };
        var json = JsonSerializer.SerializeToElement(await SendLong(LongBody(Path.GetFileNameWithoutExtension(saved))), ProtocolJson.Options);
        Assert.Equal(("refused", code), (json.GetProperty("outcome").GetString(), json.GetProperty("code").GetString()));
        Assert.Equal(vouched, json.TryGetProperty("nothingSent", out var n) && n.GetBoolean());
        // The same code on a text send is not this host's to vouch for.
        if (vouched) { Assert.False(JsonSerializer.SerializeToElement(await Send(hello, Body), ProtocolJson.Options).TryGetProperty("nothingSent", out _)); }
    }

    // #7568 review: two sends of the same text at once stage one file; the one whose move loses still names it.
    [Fact]
    public void Staging_text_whose_file_is_held_open_by_another_send_of_it_still_names_that_file()
    {
        var text = new string('y', 5000);
        var first = LongMessages.Stage(LongFolder, Device + "/" + Sess, text, DateTimeOffset.UtcNow);
        var later = DateTimeOffset.UtcNow.AddDays(3);
        using (new FileStream(first, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal(first, LongMessages.Stage(LongFolder, Device + "/" + Sess, text, later));
        }
        // Reused, it is kept a week from this send, as if written anew.
        Assert.Equal(later.UtcDateTime, File.GetLastWriteTimeUtc(first));
        Assert.Equal(LongMessages.Header(Device + "/" + Sess) + text, File.ReadAllText(first));
        Assert.Empty(Directory.GetFiles(LongFolder, "*.part"));
        // A held file whose bytes were changed is never named for this text.
        File.WriteAllText(first, "changed");
        using (new FileStream(first, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var x = Record.Exception(() => LongMessages.Stage(LongFolder, Device + "/" + Sess, text, DateTimeOffset.UtcNow));
            Assert.True(x is IOException or UnauthorizedAccessException, x?.ToString());
        }
        Assert.Empty(Directory.GetFiles(LongFolder, "*.part"));
    }

    [Theory]
    [InlineData("name")]
    [InlineData("chars")]
    [InlineData("missing")]
    [InlineData("changed")]
    [InlineData("otherSession")]
    [InlineData("both")]
    [InlineData("noFolder")]
    public async Task A_long_text_that_does_not_check_out_is_refused_and_nothing_is_sent(string fault)
    {
        var text = new string('x', 5000);
        var saved = LongMessages.StageRaw(LongFolder, Device + "/" + (fault == "otherSession" ? "agent_bridge_fedcba9876543210" : Sess), text, DateTimeOffset.UtcNow);
        var name = Path.GetFileNameWithoutExtension(saved);
        if (fault == "changed") { File.WriteAllText(saved, new string('y', 5000)); }
        if (fault == "missing") { File.Delete(saved); }
        var json = LongBody(fault == "name" ? "zz" + name[2..] : name, fault == "chars" ? 4096 : 5000, fault == "both");
        var e = await Assert.ThrowsAnyAsync<Exception>(() => SendLong(json, fault != "noFolder"));
        Assert.Matches(fault switch { "name" or "chars" => "^refused: badRequest:", "both" => "^refused: badText:", "noFolder" => "^refused: longTextUnavailable:", _ => "^refused: badLongText:" }, e.Message);
        Assert.Empty(sender.Calls);
        Assert.False(Directory.Exists(Path.Combine(root, AgentAuditLog.FolderName)));
    }
    sealed class Sender : ILiteSender
    {
        public List<(AgentCredential Caller, LiteSendInput Input)> Calls { get; } = [];
        public LiteOutcome Next { get; set; } = new(LiteKind.Delivered, null, "r");
        public Task<LiteOutcome>? Pending { get; set; }
        public Action? BeforeSend { get; set; }
        public Task<LiteOutcome> SendAsync(AgentCredential caller, LiteSendInput input, CancellationToken ct) { BeforeSend?.Invoke(); Calls.Add((caller, input)); return Pending ?? Task.FromResult(Next); }
    }

    sealed class Chan : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => true;
        public Task Closed => Task.Delay(Timeout.Infinite);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }
}
