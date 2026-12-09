using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Reaping;
using AgentBridge.Host.Supervision;
using Xunit;

public sealed class SupervisorActionAdapterTests
{
    static readonly SupervisorActionIntent Intent = new(Guid.NewGuid(), new("fixture", Guid.NewGuid(),
        "12345678-1234-1234-1234-123456789abc", Guid.NewGuid(),
        new(42, DateTimeOffset.Parse("2026-12-01T08:00:00Z"))), SupervisorActionKind.Probe);
    readonly List<AgentAuditEntry> receipts = [];
    readonly List<string> logs = [];
    bool enabled, writable = true;
    int calls;

    SupervisorActionAdapter Adapter(ISupervisorActionBoundary? boundary = null) =>
        new(() => new SessionReaperSettings { SupervisorActions = enabled }, entry =>
        {
            if (!writable) return false;
            receipts.Add(entry);
            return true;
        }, logs.Add, boundary);

    [Theory]
    [InlineData("{}", "End")]
    [InlineData("{}", "Recover")]
    [InlineData("{}", "NotifySession")]
    [InlineData("""{"reaper":{"live":true,"stalePolicy":true}}""", "Probe")]
    [InlineData("""{"reaper":{"supervisorActions":false}}""", "Probe")]
    public async Task Disabled_actions_are_refused_and_logged_without_entering_the_boundary(string json, string kind)
    {
        using var document = JsonDocument.Parse(json);
        var adapter = new SupervisorActionAdapter(() => SessionReaperSettings.Read(document.RootElement),
            entry => { receipts.Add(entry); return true; }, logs.Add,
            new Boundary((_, _) => { calls++; return Task.FromResult(SupervisorActionOutcome.Verified); }));
        var result = await adapter.ExecuteAsync(Intent with { Kind = Enum.Parse<SupervisorActionKind>(kind) });
        Assert.Equal(SupervisorActionOutcome.Refused, result.Outcome);
        Assert.Equal("disabled", result.Reason);
        Assert.False(result.ReceiptWritten);
        Assert.Equal(0, calls);
        Assert.Empty(receipts);
        Assert.Contains("disabled", Assert.Single(logs));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("1")]
    [InlineData("\"true\"")]
    public void The_action_switch_requires_an_explicit_boolean(string value)
    {
        using var document = JsonDocument.Parse("""{"reaper":{"supervisorActions":""" + value + "}}");
        Assert.Throws<JsonException>(() => SessionReaperSettings.Read(document.RootElement));
    }

    [Fact]
    public async Task Disabled_invalid_intents_do_not_consume_shared_audit_quota()
    {
        var result = await Adapter().ExecuteAsync(Intent with { Request = Guid.Empty });
        Assert.Equal("disabled", result.Reason);
        Assert.Empty(receipts);
        Assert.Contains("disabled", Assert.Single(logs));
    }

    [Fact]
    public async Task Enabled_actions_persist_intent_before_the_native_boundary_and_record_its_actual_outcome()
    {
        using var document = JsonDocument.Parse("""{"reaper":{"supervisorActions":true}}""");
        enabled = SessionReaperSettings.Read(document.RootElement).SupervisorActions;
        var adapter = Adapter(new Boundary((intent, _) =>
        {
            Assert.Equal(Intent, intent);
            Assert.Equal("attempted", Assert.Single(receipts).Outcome);
            calls++;
            return Task.FromResult(SupervisorActionOutcome.Requested);
        }));
        var result = await adapter.ExecuteAsync(Intent);
        Assert.Equal(SupervisorActionOutcome.Requested, result.Outcome);
        Assert.True(result.ReceiptWritten);
        Assert.Equal(1, calls);
        Assert.Equal(["attempted", "requested"], receipts.Select(r => r.Outcome));
        Assert.All(receipts, row =>
        {
            Assert.Equal(Intent.Request.ToString(), row.Request);
            Assert.Equal(Intent.Target.Session, row.Target);
            Assert.Equal("supervisor.probe", row.Action);
            Assert.Null(row.Gate);
        });
    }

    [Theory]
    [InlineData("Refused")]
    [InlineData("Unknown")]
    [InlineData("Verified")]
    public async Task The_boundary_result_is_never_promoted_to_a_verified_effect(string value)
    {
        var outcome = Enum.Parse<SupervisorActionOutcome>(value);
        enabled = true;
        var result = await Adapter(new Boundary((_, _) => Task.FromResult(outcome))).ExecuteAsync(Intent);
        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(outcome.ToString().ToLowerInvariant(), receipts.Last().Outcome);
    }

    [Fact]
    public async Task Enabling_the_switch_does_not_supply_native_authority()
    {
        enabled = true;
        var result = await Adapter().ExecuteAsync(Intent);
        Assert.Equal(SupervisorActionOutcome.Refused, result.Outcome);
        Assert.Equal("boundary-unavailable", result.Reason);
        Assert.Equal("refused", Assert.Single(receipts).Outcome);
    }

    [Fact]
    public async Task A_failed_intent_receipt_never_dispatches()
    {
        enabled = true;
        writable = false;
        var result = await Adapter(new Boundary((_, _) =>
        {
            calls++;
            return Task.FromResult(SupervisorActionOutcome.Verified);
        })).ExecuteAsync(Intent);
        Assert.Equal(SupervisorActionOutcome.Refused, result.Outcome);
        Assert.Equal("audit-unavailable", result.Reason);
        Assert.False(result.ReceiptWritten);
        Assert.Equal(0, calls);
        Assert.NotEmpty(logs);
    }

    [Theory]
    [InlineData("Refused")]
    [InlineData("Requested")]
    [InlineData("Verified")]
    [InlineData("Unknown")]
    public async Task A_failed_terminal_receipt_preserves_uncertainty_and_never_retries(string value)
    {
        enabled = true;
        var result = await Adapter(new Boundary((_, _) =>
        {
            calls++;
            writable = false;
            return Task.FromResult(Enum.Parse<SupervisorActionOutcome>(value));
        })).ExecuteAsync(Intent);
        Assert.Equal(SupervisorActionOutcome.Unknown, result.Outcome);
        Assert.False(result.ReceiptWritten);
        Assert.Equal(1, calls);
        Assert.Equal("attempted", Assert.Single(receipts).Outcome);
        Assert.Contains(logs, line => line.Contains("audit-unavailable"));
    }

    [Fact]
    public async Task Boundary_exceptions_remain_visible_with_an_unknown_receipt_and_no_exception_text_in_logs()
    {
        enabled = true;
        await Assert.ThrowsAsync<IOException>(() => Adapter(new Boundary((_, _) =>
            throw new IOException("private-fixture"))).ExecuteAsync(Intent));
        Assert.Equal(["attempted", "unknown"], receipts.Select(r => r.Outcome));
        Assert.DoesNotContain(logs, line => line.Contains("private-fixture"));
    }

    [Fact]
    public async Task Unreadable_settings_are_audited_and_propagate_without_dispatch()
    {
        var adapter = new SupervisorActionAdapter(() => throw new JsonException("private-fixture"),
            entry => { receipts.Add(entry); return true; }, logs.Add);
        await Assert.ThrowsAsync<JsonException>(() => adapter.ExecuteAsync(Intent));
        Assert.Equal("refused", Assert.Single(receipts).Outcome);
        Assert.Contains("settings-unavailable", Assert.Single(logs));
    }

    [Fact]
    public async Task An_unsupported_boundary_result_is_recorded_as_unknown()
    {
        enabled = true;
        var result = await Adapter(new Boundary((_, _) =>
            Task.FromResult((SupervisorActionOutcome)99))).ExecuteAsync(Intent);
        Assert.Equal(SupervisorActionOutcome.Unknown, result.Outcome);
        Assert.Equal("unknown", receipts.Last().Outcome);
    }

    [Fact]
    public async Task A_malformed_session_is_never_copied_into_a_receipt()
    {
        enabled = true;
        var result = await Adapter().ExecuteAsync(Intent with
        { Target = Intent.Target with { Session = "private-fixture" } });
        Assert.Equal("invalid-intent", result.Reason);
        Assert.Equal("unknown", Assert.Single(receipts).Target);
    }

    [Theory]
    [InlineData("request")]
    [InlineData("kind")]
    [InlineData("host")]
    [InlineData("launch")]
    [InlineData("session")]
    [InlineData("process")]
    [InlineData("started")]
    public async Task Missing_process_identity_or_invalid_operation_is_audited_as_a_refusal(string problem)
    {
        enabled = true;
        var invalid = problem switch
        {
            "request" => Intent with { Request = Guid.Empty },
            "kind" => Intent with { Kind = (SupervisorActionKind)99 },
            "host" => Intent with { Target = Intent.Target with { HostRun = Guid.Empty } },
            "launch" => Intent with { Target = Intent.Target with { Launch = Guid.Empty } },
            "session" => Intent with { Target = Intent.Target with { Session = Guid.Empty.ToString() } },
            "process" => Intent with { Target = Intent.Target with { Process = new(0, Intent.Target.Process.StartedAt) } },
            _ => Intent with { Target = Intent.Target with { Process = new(42, null) } },
        };
        var result = await Adapter().ExecuteAsync(invalid);
        Assert.Equal(SupervisorActionOutcome.Refused, result.Outcome);
        Assert.Equal("invalid-intent", result.Reason);
        Assert.Single(receipts);
    }

    [Fact]
    public async Task Cancellation_before_dispatch_is_not_a_completed_action()
    {
        enabled = true;
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Adapter(new Boundary((_, _) =>
        {
            calls++;
            return Task.FromResult(SupervisorActionOutcome.Verified);
        })).ExecuteAsync(Intent, cancel.Token));
        Assert.Equal(0, calls);
        Assert.Equal(["attempted", "unknown"], receipts.Select(r => r.Outcome));
    }

    [Theory]
    [InlineData("settings", false)]
    [InlineData("settings", true)]
    [InlineData("boundary", false)]
    [InlineData("boundary", true)]
    [InlineData("cancellation", false)]
    [InlineData("cancellation", true)]
    public async Task Throwing_sinks_preserve_the_original_exception_and_available_receipts(string stage, bool throwAudit)
    {
        Exception original = stage == "cancellation" ? new OperationCanceledException() : new IOException();
        var adapter = new SupervisorActionAdapter(
            () => stage == "settings" ? throw original : new SessionReaperSettings { SupervisorActions = true },
            entry => { if (throwAudit && (stage == "settings" || receipts.Count > 0)) throw new IOException(); receipts.Add(entry); return true; },
            _ => throw new InvalidOperationException(),
            new Boundary((_, _) => throw original));
        var caught = await Record.ExceptionAsync(() => adapter.ExecuteAsync(Intent));
        Assert.Same(original, caught);
        string[] expected = stage == "settings" ? ["refused"] : ["attempted", "unknown"];
        if (throwAudit) expected = expected[..^1];
        Assert.Equal(expected, receipts.Select(row => row.Outcome));
    }

    [Theory]
    [InlineData("disabled", "Refused", false)]
    [InlineData("success", "Verified", true)]
    [InlineData("intent", "Refused", false)]
    [InlineData("terminal", "Unknown", false)]
    public async Task A_throwing_log_does_not_change_the_action_result(
        string stage, string outcome, bool receiptWritten)
    {
        var adapter = new SupervisorActionAdapter(
            () => new SessionReaperSettings { SupervisorActions = stage != "disabled" },
            entry => { receipts.Add(entry); return stage != "intent" && (stage != "terminal" || calls == 0); },
            _ => throw new IOException(), new Boundary((_, _) =>
            {
                calls++;
                return Task.FromResult(SupervisorActionOutcome.Verified);
            }));
        var result = await adapter.ExecuteAsync(Intent);
        Assert.Equal(outcome, result.Outcome.ToString());
        Assert.Equal(receiptWritten, result.ReceiptWritten);
        Assert.Equal(stage is "success" or "terminal" ? 1 : 0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_throwing_audit_sink_refuses_dispatch_or_preserves_terminal_uncertainty(bool terminal)
    {
        var adapter = new SupervisorActionAdapter(() => new SessionReaperSettings { SupervisorActions = true },
            entry => { if (!terminal || calls > 0) throw new IOException("private-fixture"); receipts.Add(entry); return true; },
            logs.Add, new Boundary((_, _) => { calls++; return Task.FromResult(SupervisorActionOutcome.Verified); }));
        var result = await adapter.ExecuteAsync(Intent);
        Assert.Equal(terminal ? SupervisorActionOutcome.Unknown : SupervisorActionOutcome.Refused, result.Outcome);
        Assert.Equal("audit-unavailable", result.Reason);
        Assert.False(result.ReceiptWritten);
        Assert.Equal(terminal ? 1 : 0, calls);
        Assert.Equal(terminal ? 1 : 0, receipts.Count);
        Assert.Contains("audit-unavailable", Assert.Single(logs));
        Assert.DoesNotContain(logs, line => line.Contains("private-fixture"));
    }

    sealed class Boundary(Func<SupervisorActionIntent, CancellationToken, Task<SupervisorActionOutcome>> execute)
        : ISupervisorActionBoundary
    {
        public Task<SupervisorActionOutcome> ExecuteAsync(SupervisorActionIntent intent, CancellationToken ct) =>
            execute(intent, ct);
    }
}
