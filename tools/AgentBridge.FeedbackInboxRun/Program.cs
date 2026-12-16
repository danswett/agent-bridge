using AgentBridge.FeedbackInbox;
using Azure;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Azure.Storage.Blobs;

// feedback-inbox-run: one sweep of the beta feedback inbox (docs/feedback-inbox.md "Run once"). Azure sign-in is the workflow's
// (azure/login through GitHub OIDC, read by DefaultAzureCredential); GitHub writes use the workflow's GITHUB_TOKEN.
if (FeedbackInboxRunOnce.Parse(args) is not { } settings)
{
    Console.Error.WriteLine("usage: " + FeedbackInboxRunOnce.UsageText);
    return FeedbackInboxRunOnce.Usage;
}
if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GITHUB_TOKEN")))
{
    Console.Error.WriteLine("feedback inbox: GITHUB_TOKEN is not set");
    return FeedbackInboxRunOnce.Usage;
}

var credential = new DefaultAzureCredential();
var secrets = new SecretClient(settings.Vault, credential);
// The reporters' user and machine names to mask in issue notes (Eng ruling m242): comma lists from the workflow's secrets, when set.
static string[] Names(string variable) => (Environment.GetEnvironmentVariable(variable) ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
using var store = new FeedbackGitHubPrivateStore(new EnvironmentToken(), Names("FEEDBACK_MASK_USERS"), Names("FEEDBACK_MASK_MACHINES"));
return await FeedbackInboxRunOnce.RunAsync(settings, new AzureFeedbackBlobReader(new BlobContainerClient(settings.Container, credential)),
    async (name, version, ct) =>
    {
        try
        {
            var secret = (await secrets.GetSecretAsync(name, version, ct)).Value;
            return new(secret.Value, secret.Properties.ContentType);
        }
        catch (RequestFailedException e) when (e.Status == 404) { return null; }
        catch (RequestFailedException e) { throw new FeedbackInboxTransientException("The feedback recipient key could not be read.", e); }
        catch (AuthenticationFailedException e) { throw new FeedbackInboxTransientException("Azure sign-in is unavailable.", e); }
    }, store, Console.Out);

sealed class EnvironmentToken : IFeedbackGitHubTokenProvider
{
    public Task<string> GetAsync(CancellationToken cancellationToken) => Task.FromResult(Environment.GetEnvironmentVariable("GITHUB_TOKEN") ?? "");
}
