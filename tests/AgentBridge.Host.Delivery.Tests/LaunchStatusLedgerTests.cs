using System.Text.Json;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

public sealed class LaunchStatusLedgerTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-launch-ledger-" + Guid.NewGuid().ToString("N"));
    readonly List<string> logs = [];
    const string Request = "abcdef00-0000-4000-8000-000000000001";
    const string Source = "abcdef00-0000-4000-8000-000000000002";
    const string Session = "ABCDEF00-0000-4000-8000-000000000003";
    static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-12-04T04:00:00-08:00");

    public void Dispose() { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    LaunchStatusLedger Open() => new(folder, logs.Add);

    [Theory]
    [InlineData("started")]
    [InlineData("failed")]
    public void Mixed_case_alias_receives_late_completion_across_restart(string outcome)
    {
        Assert.True(Open().Publish(new(Request, "unconfirmed", null, "allowAll", false, At)
        { SourceRequest = Source.ToUpperInvariant(), Principal = "caller" }));
        var ledger = Open();
        Assert.True(ledger.Publish(new(Source, outcome, outcome == "started" ? Session : null, null, false, At.AddMinutes(1))
        { Principal = "caller" }));

        var row = Assert.Single(Open().Read());
        Assert.Equal(Request, row.Request);
        Assert.Equal(Source, row.SourceRequest);
        Assert.Equal(outcome, row.Outcome);
        Assert.Equal(outcome == "started" ? Session : null, row.Session);
        Assert.Equal("allowAll", row.Permissions);
        Assert.Empty(logs);
    }

    [Fact]
    public void Request_casing_does_not_duplicate_or_regress_a_terminal_outcome()
    {
        var ledger = Open();
        Assert.True(ledger.Publish(new(Request.ToUpperInvariant(), "started", Session, "ask", false, At)));
        Assert.True(ledger.Publish(new(Request, "unconfirmed", null, null, false, At.AddSeconds(1))));

        var row = Assert.Single(Open().Read());
        Assert.Equal(Request, row.Request);
        Assert.Equal("started", row.Outcome);
        Assert.Equal(Session, row.Session);
        Assert.Equal("ask", row.Permissions);
    }

    [Fact]
    public void Legacy_mixed_case_alias_is_canonicalized_before_completion()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "results.json"), JsonSerializer.SerializeToUtf8Bytes(
            new[] { new LaunchStatus(Request.ToUpperInvariant(), "unconfirmed", null, null, false, At)
            { SourceRequest = Source.ToUpperInvariant() } }, ProtocolJson.Options));
        var ledger = Open();
        Assert.True(ledger.Publish(new(Source, "started", Session, "allowAll", false, At.AddSeconds(1))));

        var row = Assert.Single(Open().Read());
        Assert.Equal(Request, row.Request);
        Assert.Equal(Source, row.SourceRequest);
        Assert.Equal("started", row.Outcome);
    }

    [Fact]
    public void Persisted_case_variant_duplicate_requests_are_rejected_with_a_warning()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "results.json"), JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            new LaunchStatus(Request, "started", Session, "ask", false, At),
            new LaunchStatus(Request.ToUpperInvariant(), "failed", null, null, false, At)
        }, ProtocolJson.Options));

        Assert.Empty(Open().Read());
        Assert.Contains(logs, line => line.Contains("ledger unreadable"));
    }

    [Fact]
    public void Canonical_request_identity_keeps_case_distinct_principals_separate()
    {
        var ledger = Open();
        Assert.True(ledger.Publish(new(Request.ToUpperInvariant(), "started", Session, "ask", false, At)
        { Principal = "Caller" }));
        Assert.True(ledger.Publish(new(Request, "unconfirmed", null, null, false, At)
        { Principal = "caller" }));

        var rows = Open().Read();
        Assert.Equal(2, rows.Count);
        Assert.Equal(Session, rows.Single(r => r.Principal == "Caller").Session);
        Assert.Null(rows.Single(r => r.Principal == "caller").Session);
    }
}
