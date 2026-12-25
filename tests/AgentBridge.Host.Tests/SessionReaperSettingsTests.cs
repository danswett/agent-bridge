using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Reaping;
using Xunit;

public sealed class SessionReaperSettingsTests
{
    [Theory]
    [InlineData("protectedId")]
    [InlineData("ProtectedIds")]
    [InlineData("protectedName")]
    [InlineData("liv")]
    [InlineData("private-fixture-property")]
    public void An_unknown_setting_cannot_silently_discard_protection(string key)
    {
        var json = JsonSerializer.Serialize(new
        {
            reaper = new Dictionary<string, object>
            {
                ["live"] = true,
                ["protectedIds"] = Array.Empty<string>(),
                [key] = new[] { "private-fixture-value" },
            },
        });
        using var document = JsonDocument.Parse(json);
        var error = Assert.Throws<JsonException>(() => SessionReaperSettings.Read(document.RootElement));
        Assert.Equal("reaper contains an unknown setting", error.Message);
        var (settings, problem) = HostSettings.Parse(json, "fixture.json");
        Assert.NotNull(problem);
        Assert.Contains(error.Message, problem);
        Assert.DoesNotContain(key, problem);
        Assert.DoesNotContain("private-fixture-value", problem);
        Assert.True(settings.ReadOnly);
        Assert.False(settings.Reaper.Live);
    }

    [Fact]
    public void Every_known_setting_still_parses_without_discarding_protection()
    {
        const string id = "12345678-1234-1234-1234-123456789abc";
        var json = JsonSerializer.Serialize(new
        {
            unrelated = new { future = true },
            reaper = new
            {
                live = true, machineId = "fixture-vm", isVm = true, ownerLaptop = false,
                approvedReceipt = "fixture.json", approvedSha256 = new string('a', 64),
                protectedIds = new[] { id }, protectedNames = new[] { "fixture-keep" },
            },
        });
        var (settings, problem) = HostSettings.Parse(json, "fixture.json");
        Assert.Null(problem);
        Assert.True(settings.Reaper.Live);
        Assert.Equal([id], settings.Reaper.ProtectedIds);
        Assert.Equal(["fixture-keep"], settings.Reaper.ProtectedNames);
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("""{"reaper":{"live":true}}""", false)]
    [InlineData("""{"reaper":{"stalePolicy":false}}""", false)]
    [InlineData("""{"reaper":{"stalePolicy":true}}""", true)]
    public void Stale_planning_is_off_unless_explicitly_enabled(string json, bool expected)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(expected, SessionReaperSettings.Read(document.RootElement).StalePolicy);
    }

    [Theory]
    [InlineData("\"true\"")]
    [InlineData("1")]
    [InlineData("null")]
    public void A_non_boolean_stale_planning_setting_is_refused(string value)
    {
        using var document = JsonDocument.Parse("""{"reaper":{"stalePolicy":""" + value + "}}");
        var error = Assert.Throws<JsonException>(() => SessionReaperSettings.Read(document.RootElement));
        Assert.Equal("reaper.stalePolicy must be true or false", error.Message);
    }

    [Theory]
    [InlineData("{}", false, 10)]
    [InlineData("""{"reaper":{"unresponsiveEvidence":true}}""", true, 10)]
    [InlineData("""{"reaper":{"unresponsiveEvidence":false,"unresponsiveQuietMinutes":1}}""", false, 1)]
    [InlineData("""{"reaper":{"unresponsiveQuietMinutes":1440}}""", false, 1440)]
    public void Unresponsive_evidence_is_off_unless_enabled_with_a_ten_minute_default(string json, bool enabled, int quiet)
    {
        using var document = JsonDocument.Parse(json);
        var settings = SessionReaperSettings.Read(document.RootElement);
        Assert.Equal((enabled, quiet), (settings.UnresponsiveEvidence, settings.UnresponsiveQuietMinutes));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1441")]
    [InlineData("1.5")]
    [InlineData("\"10\"")]
    [InlineData("null")]
    public void A_quiet_period_outside_whole_minutes_one_to_a_day_is_refused(string value)
    {
        using var document = JsonDocument.Parse("""{"reaper":{"unresponsiveQuietMinutes":""" + value + "}}");
        var error = Assert.Throws<JsonException>(() => SessionReaperSettings.Read(document.RootElement));
        Assert.Equal("reaper.unresponsiveQuietMinutes must be a whole number of minutes from 1 to 1440", error.Message);
    }
}
