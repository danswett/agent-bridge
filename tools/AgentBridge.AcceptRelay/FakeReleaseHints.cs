using System.Net;

namespace AgentBridge.AcceptRelay;

// The product watcher starts immediately; acceptance must never read the real release feed.
public sealed class FakeReleaseHints : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") });
    }
}
