using System.Net;
using System.Text;
using AgentBridge.Transport;
using Xunit;

// #7608: a device-flow failure keeps what a report needs: the relay's HTTP status for any failure, and the OAuth error for the
// flow's own refusal, even when the body is empty or not JSON.
public sealed class SignInDeviceFlowFailureTests
{
    sealed class Relay(HttpStatusCode tokenStatus, string tokenBody) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(request.RequestUri!.AbsolutePath == "/v1/auth/device"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"userCode\":\"ABCD-1234\",\"verificationUri\":\"https://github.com/login/device\",\"deviceCode\":\"d\",\"interval\":0,\"expiresIn\":60}",
                        Encoding.UTF8, "application/json"),
                }
                : new HttpResponseMessage(tokenStatus) { Content = new StringContent(tokenBody, Encoding.UTF8, "application/json") });
    }

    static Task<SignInResult> Run(HttpStatusCode status, string body)
    {
        using var http = new HttpClient(new Relay(status, body));
        return SignIn.DeviceFlowAsync(http, new Uri("https://relay.example/"), (_, _) => { });
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>bad gateway</html>")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"error\"")]
    [InlineData("{\"error\":5}")]
    public async Task A_relay_failure_that_is_no_refusal_of_the_flows_keeps_its_status(string body)
    {
        var e = await Assert.ThrowsAsync<HttpRequestException>(() => Run(HttpStatusCode.BadGateway, body));
        Assert.Equal(HttpStatusCode.BadGateway, e.StatusCode);
    }

    [Fact]
    public async Task The_flows_own_refusal_is_typed_with_its_oauth_error()
    {
        var e = await Assert.ThrowsAsync<SignInRefusedException>(() => Run(HttpStatusCode.BadRequest, "{\"error\":\"expired_token\"}"));
        Assert.Equal("expired_token", e.Error);
        Assert.Equal("sign-in failed: expired_token", e.Message);
    }
}
