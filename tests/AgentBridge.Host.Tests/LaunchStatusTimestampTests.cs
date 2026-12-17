using System.Text.Json;
using AgentBridge.Host;
using Xunit;

public sealed class LaunchStatusTimestampTests
{
    const string Request = "05c60772-c29c-48af-a420-28f223ff33c5";
    const string ValidTime = "\"2026-11-21T17:00:00Z\"";

    [Theory]
    [InlineData(false, "\"not-a-date\"")]
    [InlineData(true, "\"not-a-date\"")]
    [InlineData(false, "null")]
    [InlineData(true, "null")]
    [InlineData(false, "\"2026-99-99T99:99:99Z\"")]
    [InlineData(true, "\"2026-99-99T99:99:99Z\"")]
    public async Task Invalid_timestamp_reports_unavailable_without_partial_results(bool list, string time)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var calls = 0;
        var row = Row(time);
        var response = list ? JsonSerializer.SerializeToElement(new[] { Row(ValidTime), row }) : row;
        var code = await LaunchStatusCommands.RunAsync(Args(list), Path.GetTempPath(), output, error,
            (_, op, _) =>
            {
                calls++;
                Assert.Equal(list ? "launches.list" : "launches.status", op);
                return Task.FromResult(response);
            });

        Assert.Equal(6, code);
        Assert.Empty(output.ToString());
        Assert.Contains("launches unavailable: stage=response reason=", error.ToString());
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false, "started", 0)]
    [InlineData(false, "failed", 5)]
    [InlineData(true, "started", 0)]
    [InlineData(true, "failed", 0)]
    public async Task Valid_timestamp_preserves_the_result(bool list, string outcome, int expected)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var row = Row(ValidTime, outcome);
        var response = list ? JsonSerializer.SerializeToElement(new[] { row }) : row;
        var code = await LaunchStatusCommands.RunAsync(Args(list), Path.GetTempPath(), output, error,
            (_, _, _) => Task.FromResult(response));

        Assert.Equal(expected, code);
        Assert.Empty(error.ToString());
        using var result = JsonDocument.Parse(output.ToString());
        Assert.Equal(outcome, (list ? result.RootElement[0] : result.RootElement).GetProperty("outcome").GetString());
    }

    static string[] Args(bool list) => list
        ? ["launches", "list", "--json"]
        : ["launches", "status", "--request", Request, "--json"];

    static JsonElement Row(string time, string outcome = "started") => JsonSerializer.SerializeToElement(new
    {
        request = Request, outcome, session = "0123456789abcdef", permissions = "allowAll",
        registered = true, time = JsonSerializer.Deserialize<JsonElement>(time)
    });
}
