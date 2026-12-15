using System.Net;
using AgentBridge.Host;
using AgentBridge.Local;
using Xunit;

// #7608: a failed device flow says why as a closed reason, from the exception's type and the relay's status, never its text.
public sealed class HostSignInFailureTests
{
    [Fact]
    public void Each_failure_maps_to_one_closed_reason()
    {
        Assert.Equal((SignInFailure.Cancelled, (int?)null), HostControl.SignInFailureOf(new OperationCanceledException(), cancelled: true));
        Assert.Equal((SignInFailure.Expired, (int?)null), HostControl.SignInFailureOf(new TimeoutException("sign-in code expired"), cancelled: false));
        Assert.Equal((SignInFailure.Refused, (int?)503),
            HostControl.SignInFailureOf(new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable), cancelled: false));
        Assert.Equal((SignInFailure.Unreachable, (int?)null), HostControl.SignInFailureOf(new HttpRequestException("no such host"), cancelled: false));
        Assert.Equal((SignInFailure.Unreachable, (int?)null),
            HostControl.SignInFailureOf(new TaskCanceledException("timed out", new TimeoutException()), cancelled: false));
        Assert.Equal((SignInFailure.Denied, (int?)null), HostControl.SignInFailureOf(new AgentBridge.Transport.SignInRefusedException("access_denied"), cancelled: false));
        // GitHub's own expiry of the code, as the relay forwards it.
        Assert.Equal((SignInFailure.Expired, (int?)null), HostControl.SignInFailureOf(new AgentBridge.Transport.SignInRefusedException("expired_token"), cancelled: false));
        Assert.Equal("sign-in failed: access_denied", new AgentBridge.Transport.SignInRefusedException("access_denied").Message);
        Assert.Equal((SignInFailure.Other, (int?)null), HostControl.SignInFailureOf(new InvalidOperationException("sign-in failed: not typed"), cancelled: false));
        Assert.Equal((SignInFailure.Other, (int?)null), HostControl.SignInFailureOf(new System.Text.Json.JsonException(), cancelled: false));
    }
}
