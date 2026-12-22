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
        { Principal = "caller", Profile = "fleet-base", McpProfiles = ["fleet-base", "fleet-kusto", "fleet-ado"] }));

        var row = Assert.Single(Open().Read());
        Assert.Equal(Request, row.Request);
        Assert.Equal(Source, row.SourceRequest);
        Assert.Equal(outcome, row.Outcome);
        Assert.Equal(outcome == "started" ? Session : null, row.Session);
        Assert.Equal("allowAll", row.Permissions);
        Assert.Equal("fleet-base", row.Profile);
        Assert.Equal(["fleet-base", "fleet-kusto", "fleet-ado"], row.McpProfiles);
        Assert.Empty(logs);
    }

    [Fact]
    public void Request_casing_does_not_duplicate_or_regress_a_terminal_outcome()
    {
        var ledger = Open();
        Assert.True(ledger.Publish(new(Request.ToUpperInvariant(), "started", Session, "ask", false, At) { Profile = "fleet-base", McpProfiles = ["fleet-base", "fleet-ado"] }));
        Assert.True(ledger.Publish(new(Request, "unconfirmed", null, null, false, At.AddSeconds(1))));

        var row = Assert.Single(Open().Read());
        Assert.Equal(Request, row.Request);
        Assert.Equal("started", row.Outcome);
        Assert.Equal(Session, row.Session);
        Assert.Equal("ask", row.Permissions);
        Assert.Equal("fleet-base", row.Profile);
        Assert.Equal(["fleet-base", "fleet-ado"], row.McpProfiles);
    }

    // shared-launch-brief.md T2b: the brief a launch was composed from stays on its row through later outcomes, an alias and a restart.
    [Fact]
    public void A_launch_brief_is_kept_through_outcomes_aliases_and_restart()
    {
        var brief = new LaunchBriefDigest("builder", "github", "sha256:" + new string('a', 64));
        var ledger = Open();
        Assert.True(ledger.Publish(new(Source, "starting", null, null, false, At) { Principal = "caller", Brief = brief }));
        Assert.True(ledger.Publish(new(Request, "unconfirmed", null, null, false, At) { Principal = "caller", SourceRequest = Source }));
        Assert.True(ledger.Publish(new(Source, "started", Session, "ask", false, At.AddSeconds(1)) { Principal = "caller" }));
        var row = Assert.Single(Open().Read());
        Assert.Equal(("started", brief), (row.Outcome, row.Brief));
        Assert.True(LaunchStatusLedger.Valid(row with { Session = "abcdef0000004000" }, wire: true));
        Assert.Empty(logs);
    }

    [Theory]
    [InlineData("Builder", "github", "sha256:")]
    [InlineData("builder", "", "sha256:")]
    [InlineData("builder", "github", "sha1:")]
    [InlineData("builder", "github", "")]
    [InlineData(null, "github", "sha256:")]
    public void A_malformed_launch_brief_is_not_a_valid_row(string? role, string provider, string prefix)
    {
        var digest = prefix.Length == 0 ? "" : prefix + new string('a', 64);
        Assert.False(LaunchStatusLedger.Valid(new LaunchStatus(Request, "started", Session, "ask", false, At) { Brief = new(role!, provider, digest) }));
        Assert.False(Open().Publish(new LaunchStatus(Request, "started", Session, "ask", false, At) { Brief = new(role!, provider, digest) }));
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

    [Theory]
    [InlineData("started", false)]
    [InlineData("started", true)]
    [InlineData("failed", false)]
    [InlineData("failed", true)]
    public void Legacy_split_alias_inherits_terminal_source_in_either_order(string outcome, bool aliasFirst)
    {
        var source = new LaunchStatus(Source, outcome, outcome == "started" ? Session : null, "ask", false, At.AddMinutes(1))
        { Principal = "caller", Profile = "fleet-base" };
        var alias = new LaunchStatus(Request, "unconfirmed", null, "ask", false, At)
        { SourceRequest = Source.ToUpperInvariant(), Principal = "caller" };
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "results.json"), JsonSerializer.SerializeToUtf8Bytes(
            aliasFirst ? new[] { alias, source } : new[] { source, alias }, ProtocolJson.Options));

        var ledger = Open();
        var expected = source with { Request = Request, SourceRequest = Source };
        Assert.Equal(expected, ledger.Read().Single(r => r.Request == Request));
        Assert.Contains(source, ledger.Read());
        Assert.True(ledger.Publish(source with { Outcome = "unconfirmed", Session = null, Time = At.AddMinutes(2) }));
        var after = Open().Read().Single(r => r.Request == Request);
        Assert.Equal(expected with { Time = after.Time }, after);
        Assert.Empty(logs);
    }

    [Theory]
    [InlineData("starting")]
    [InlineData("unconfirmed")]
    public void Reload_does_not_infer_completion_from_an_unresolved_source(string outcome)
    {
        var source = new LaunchStatus(Source, outcome, null, "ask", false, At.AddMinutes(1))
        { Principal = "caller" };
        var alias = new LaunchStatus(Request, "unconfirmed", null, "allowAll", false, At)
        { SourceRequest = Source.ToUpperInvariant(), Principal = "caller" };
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "results.json"), JsonSerializer.SerializeToUtf8Bytes(
            new[] { source, alias }, ProtocolJson.Options));

        var rows = Open().Read();
        Assert.Contains(source with { Outcome = "unconfirmed" }, rows);
        Assert.Contains(alias with { SourceRequest = Source }, rows);
        Assert.Empty(logs);
    }

    [Fact]
    public void Reload_does_not_inherit_an_unrelated_terminal_request()
    {
        var source = new LaunchStatus(Source, "started", Session, "ask", false, At.AddMinutes(1))
        { Principal = "caller" };
        var alias = new LaunchStatus(Request, "unconfirmed", null, "allowAll", false, At)
        { SourceRequest = "abcdef00-0000-4000-8000-000000000004", Principal = "caller" };
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "results.json"), JsonSerializer.SerializeToUtf8Bytes(
            new[] { source, alias }, ProtocolJson.Options));

        var rows = Open().Read();
        Assert.Contains(source, rows);
        Assert.Contains(alias, rows);
        Assert.Empty(logs);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Reload_preserves_terminal_rows_and_case_distinct_principals(bool terminalAlias, bool aliasFirst)
    {
        var source = new LaunchStatus(Source, "started", Session, "ask", false, At.AddMinutes(1))
        { Principal = "caller" };
        var alias = new LaunchStatus(Request, terminalAlias ? "failed" : "unconfirmed", null, "allowAll", false, At)
        { SourceRequest = Source.ToUpperInvariant(), Principal = terminalAlias ? "caller" : "Caller" };
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "results.json"), JsonSerializer.SerializeToUtf8Bytes(
            aliasFirst ? new[] { alias, source } : new[] { source, alias }, ProtocolJson.Options));

        var rows = Open().Read();
        Assert.Equal(2, rows.Count);
        Assert.Contains(source, rows);
        Assert.Contains(alias with { SourceRequest = Source }, rows);
        Assert.Empty(logs);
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
