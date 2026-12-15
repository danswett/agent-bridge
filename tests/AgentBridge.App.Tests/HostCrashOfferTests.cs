using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.App.Core.Feedback;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.App.Tests;

// #742: a host crash is offered on the app's next launch like an app crash, once, as closed fields only.
public sealed class HostCrashOfferTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    static JsonElement Record(long seq, DateTimeOffset at, string type = "System.InvalidOperationException", JournalKind kind = JournalKind.UnhandledException) =>
        JsonSerializer.Deserialize<JsonElement>(JournalCodec.Write(JournalContract.Fit(JournalContract.Draft(kind, JournalOutcome.Failed, version: "0.1.42",
            exception: new JournalException(type, [])) with { Seq = seq, AtUtc = at })!));

    [Fact]
    public void The_newest_crash_not_offered_before_is_a_host_run_with_its_release_and_type()
    {
        var crashes = new HostCrashesResult([JsonSerializer.Deserialize<JsonElement>("""{"schema":1}"""), Record(3, T0), Record(2, T0.AddHours(-1))]);

        var (run, at) = HostCrashOffer.Newest(crashes, T0.AddHours(-1))!.Value;

        Assert.Equal((true, "0.1.42", "System.InvalidOperationException", RecoveryFeedback.HostComponent, T0), (run.Unclean, run.Version, run.Crash, run.Component, at));
        Assert.Null(HostCrashOffer.Newest(crashes, T0));
        Assert.Null(HostCrashOffer.Newest(new([]), null));
    }

    [Fact]
    public void The_offer_is_remembered_by_time_and_a_lost_store_offers_again()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ab-hostcrash-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(dir, "runs", "default", "host-crash-offered.txt");
        try
        {
            Assert.Null(HostCrashOffer.OfferedUpTo(file));
            HostCrashOffer.Offered(file, T0);
            Assert.Equal(T0, HostCrashOffer.OfferedUpTo(file));
            File.WriteAllText(file, "garbage");
            Assert.Null(HostCrashOffer.OfferedUpTo(file));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task The_host_report_names_its_component_and_carries_only_the_allowlisted_fields()
    {
        var run = HostCrashOffer.Newest(new([Record(1, T0)]), null)!.Value.Run;

        var bundle = Assert.IsType<FeedbackGatherResult.Ready>(await new RunRecoverySource(run).GatherAsync(new(), null, default)).Bundle;

        using var doc = JsonDocument.Parse(bundle.CanonicalBytes);
        var recovery = doc.RootElement.GetProperty("recovery");
        Assert.Equal(("crash", "System.InvalidOperationException", "host"), (recovery.GetProperty("Stage").GetString(),
            recovery.GetProperty("ExceptionType").GetString(), recovery.GetProperty("Component").GetString()));
        Assert.True(RecoveryFeedback.IsAllowed(doc.RootElement));
        Assert.Equal("Host crash", Assert.Single(bundle.Items).Label);
        Assert.StartsWith("The Slipgates host stopped unexpectedly. ", RecoveryOffer.Notice(true, FeedbackAvailability.Available, host: true));
    }

    [Theory]
    [InlineData("\"Component\":\"app\"")]
    [InlineData("\"Component\":1")]
    [InlineData("\"Component\":null")]
    [InlineData("\"Component\":\"host\",\"Component\":\"host\"")]
    public void Only_the_host_component_is_allowed(string component)
    {
        var json = $$$"""{"schema":"{{{FeedbackLimits.Schema}}}","bundleId":"AAAAAAAAAAAAAAAAAAAAAA","createdAt":"2026-11-18T12:00:00Z","recovery":{"Version":"1.2.3","Stage":"crash","StartedAt":null,"HangAt":null,"SecondsStalled":null,"ExceptionType":null,"HResult":null,{{{component}}}}}""";
        using var doc = JsonDocument.Parse(json);
        Assert.False(RecoveryFeedback.IsAllowed(doc.RootElement));
        using var host = JsonDocument.Parse(json.Replace(component, "\"Component\":\"host\"", StringComparison.Ordinal));
        Assert.True(RecoveryFeedback.IsAllowed(host.RootElement));
    }
}