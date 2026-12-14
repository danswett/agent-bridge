using System.Text.Json;
using AgentBridge.Host;
using Xunit;

// L3c: the keeper verb reads only a well-formed registration ack, and refuses a bad command line before touching the pipe.
public sealed class KeeperCommandTests
{
    static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    [Fact]
    public void A_registered_ack_gives_the_hosts_details_and_a_refusal_gives_its_reason()
    {
        var (host, refused) = KeeperCommand.ReadAck(Json(new { result = "registered", account = "acct", store = @"C:\store", copilot = @"C:\tools\copilot.exe" }));
        Assert.Equal((new KeeperHostDetails("acct", @"C:\store", @"C:\tools\copilot.exe"), (string?)null), (host, refused));

        Assert.Equal((null, "version"), KeeperCommand.ReadAck(Json(new { result = "refused", reason = "version", message = "x" })));
    }

    public static TheoryData<object> BadAcks => new()
    {
        new { result = "registered" },
        new { result = "registered", account = "acct", store = "relative", copilot = @"C:\tools\copilot.exe" },
        new { result = "registered", account = "", store = @"C:\store", copilot = @"C:\tools\copilot.exe" },
        new { result = "registered", account = "acct", store = @"C:\store", copilot = "copilot" },
    };

    [Theory, MemberData(nameof(BadAcks))]
    public void An_incomplete_or_relative_ack_is_refused(object ack) => Assert.Equal((null, "bad-ack"), KeeperCommand.ReadAck(Json(ack)));

    [Theory]
    [InlineData("--profile")]
    [InlineData("--profile", "bad/name")]
    [InlineData("--request", "not-a-guid")]
    public async Task A_bad_command_line_is_refused_before_anything_starts(params string[] rest)
    {
        var error = new StringWriter();
        Assert.Equal(2, await KeeperCommand.RunAsync(["keeper", .. rest], Path.GetTempPath(), error));
        Assert.StartsWith("keeper:", error.ToString());
    }
}
