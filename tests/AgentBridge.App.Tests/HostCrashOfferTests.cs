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

        var (run, id, _) = HostCrashOffer.Newest(crashes, new HashSet<string>())!.Value;

        Assert.Equal((true, "0.1.42", "System.InvalidOperationException", RecoveryFeedback.HostComponent, HostCrashOffer.Id(3, T0)),
            (run.Unclean, run.Version, run.Crash, run.Component, id));
        Assert.Null(HostCrashOffer.Newest(new([]), new HashSet<string>()));
    }

    // Eng m92: each record is offered once, by its id (journal seq and time), not by a time watermark: an older crash not
    // offered yet still comes, and one with the same time but another seq is a different record.
    [Fact]
    public void Each_crash_is_offered_once_by_its_record_id()
    {
        var crashes = new HostCrashesResult([Record(3, T0), Record(2, T0.AddHours(-1)), Record(1, T0.AddHours(-1))]);
        var offered = new HashSet<string>();

        var seen = new List<string>();
        while (HostCrashOffer.Newest(crashes, offered) is { } next) { seen.Add(next.Id); offered.Add(next.Id); }

        Assert.Equal([HostCrashOffer.Id(3, T0), HostCrashOffer.Id(2, T0.AddHours(-1)), HostCrashOffer.Id(1, T0.AddHours(-1))], seen);
    }

    // One failure the host journals twice (its serve loop's failed HostStopped, then the unhandled exception) is one offer:
    // offering it marks both, so the next launch does not report the same failure again.
    [Fact]
    public void Records_seconds_apart_are_one_incident_and_offered_once()
    {
        var crashes = new HostCrashesResult([Record(9, T0.AddSeconds(1)), Record(8, T0, kind: JournalKind.HostStopped), Record(5, T0.AddHours(-1))]);
        var offered = new HashSet<string>();

        var first = HostCrashOffer.Newest(crashes, offered)!.Value;
        Assert.Equal([HostCrashOffer.Id(9, T0.AddSeconds(1)), HostCrashOffer.Id(8, T0)], first.Incident);
        offered.UnionWith(first.Incident);

        Assert.Equal(HostCrashOffer.Id(5, T0.AddHours(-1)), HostCrashOffer.Newest(crashes, offered)!.Value.Id);
    }

    [Fact]
    public void The_offered_ids_are_remembered_capped_and_a_lost_store_offers_again()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ab-hostcrash-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(dir, "runs", "default", "host-crash-offered.txt");
        try
        {
            Assert.Empty(HostCrashOffer.OfferedIds(file));
            HostCrashOffer.Offered(file, [HostCrashOffer.Id(3, T0)]);
            Assert.Equal([HostCrashOffer.Id(3, T0)], HostCrashOffer.OfferedIds(file));
            for (var i = 0; i < HostCrashOffer.MaxRemembered + 5; i++) { HostCrashOffer.Offered(file, [HostCrashOffer.Id(100 + i, T0)]); }
            var kept = HostCrashOffer.OfferedIds(file);
            Assert.Equal(HostCrashOffer.MaxRemembered, kept.Count);
            Assert.Contains(HostCrashOffer.Id(100 + HostCrashOffer.MaxRemembered + 4, T0), kept);
            File.Delete(file);
            Assert.Empty(HostCrashOffer.OfferedIds(file));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task The_host_report_names_its_component_and_carries_only_the_allowlisted_fields()
    {
        var run = HostCrashOffer.Newest(new([Record(1, T0)]), new HashSet<string>())!.Value.Run;

        var bundle = Assert.IsType<FeedbackGatherResult.Ready>(await new RunRecoverySource(run).GatherAsync(new(), null, default)).Bundle;

        using var doc = JsonDocument.Parse(bundle.CanonicalBytes);
        var recovery = doc.RootElement.GetProperty("recovery");
        Assert.Equal(("crash", "System.InvalidOperationException", "host"), (recovery.GetProperty("Stage").GetString(),
            recovery.GetProperty("ExceptionType").GetString(), recovery.GetProperty("Component").GetString()));
        Assert.True(RecoveryFeedback.IsAllowed(doc.RootElement));
        Assert.Equal("Host crash", Assert.Single(bundle.Items).Label);
        // #5847 P3: host and hook reports name no methods, as Settings says.
        Assert.False(recovery.TryGetProperty("Frames", out _));
        Assert.StartsWith("Structured metadata only.", bundle.Items[0].Summary);
        Assert.StartsWith($"The {Product.Name} host stopped unexpectedly. ", RecoveryOffer.Notice(true, FeedbackAvailability.Available, HostCrashOffer.Component));
    }

    [Fact]
    public async Task A_hook_failure_is_offered_as_the_hook_and_its_report_names_it()
    {
        var run = HostCrashOffer.Newest(new([Record(1, T0, kind: JournalKind.HookFailed)]), new HashSet<string>())!.Value.Run;
        Assert.Equal((HostCrashOffer.HookComponent, "System.InvalidOperationException"), (run.Component, run.Crash));
        // A hook failure beside a host crash is its own incident, not marked offered with the host's.
        Assert.Equal([HostCrashOffer.Id(2, T0.AddSeconds(1))],
            HostCrashOffer.Newest(new([Record(2, T0.AddSeconds(1), kind: JournalKind.HookFailed), Record(1, T0)]), new HashSet<string>())!.Value.Incident);

        var bundle = Assert.IsType<FeedbackGatherResult.Ready>(await new RunRecoverySource(run).GatherAsync(new(), null, default)).Bundle;

        using var doc = JsonDocument.Parse(bundle.CanonicalBytes);
        Assert.Equal("hook", doc.RootElement.GetProperty("recovery").GetProperty("Component").GetString());
        Assert.True(RecoveryFeedback.IsAllowed(doc.RootElement));
        Assert.Equal("Hook crash", Assert.Single(bundle.Items).Label);
        Assert.StartsWith($"The {Product.Name} agent hook failed. ", RecoveryOffer.Notice(true, FeedbackAvailability.Available, HostCrashOffer.HookComponent));
    }

    [Theory]
    [InlineData("\"Component\":\"app\"")]
    [InlineData("\"Component\":1")]
    [InlineData("\"Component\":null")]
    [InlineData("\"Component\":\"host\",\"Component\":\"host\"")]
    public void Only_the_host_and_hook_components_are_allowed(string component)
    {
        var json = $$$"""{"schema":"{{{FeedbackLimits.Schema}}}","bundleId":"AAAAAAAAAAAAAAAAAAAAAA","createdAt":"2026-11-18T12:00:00Z","recovery":{"Version":"1.2.3","Stage":"crash","StartedAt":null,"HangAt":null,"SecondsStalled":null,"ExceptionType":null,"HResult":null,{{{component}}}}}""";
        using var doc = JsonDocument.Parse(json);
        Assert.False(RecoveryFeedback.IsAllowed(doc.RootElement));
        using var host = JsonDocument.Parse(json.Replace(component, "\"Component\":\"host\"", StringComparison.Ordinal));
        Assert.True(RecoveryFeedback.IsAllowed(host.RootElement));
        using var hook = JsonDocument.Parse(json.Replace(component, "\"Component\":\"hook\"", StringComparison.Ordinal));
        Assert.True(RecoveryFeedback.IsAllowed(hook.RootElement));
    }
}