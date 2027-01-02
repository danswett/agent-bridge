using Azure;
using Azure.Security.KeyVault.Secrets;

namespace AgentBridge.FeedbackInbox;

// #6310 (crash reports 2 of 4): FeedbackSecretKeyProvider's secret binding over the worker's own vault (docs/feedback-custody.md:
// vault sg-feedback-prod, read by the worker's managed identity, whose credential the host supplies with the SecretClient).
// A configured name may pin the immutable version the custody packet records ("name/version"). The secret's content type must
// be x25519-raw-base64url. Not there (404) is null, which the provider reports as an unavailable key, so the report stays
// pending; a vault that cannot be reached or refuses this identity just now is transient. Nothing here carries the secret's
// value, or a response body, into an exception or a log.
public static class FeedbackKeyVaultSecrets
{
    public static Func<string, CancellationToken, Task<string?>> Reader(SecretClient client) => async (configured, cancellationToken) =>
    {
        var slash = configured.IndexOf('/');
        var (name, version) = slash < 0 ? (configured, null) : (configured[..slash], configured[(slash + 1)..]);
        if (name.Length == 0 || version is { Length: 0 }) { throw new InvalidOperationException("The configured feedback key secret name is invalid."); }
        KeyVaultSecret secret;
        try { secret = (await client.GetSecretAsync(name, version, cancellationToken)).Value; }
        catch (RequestFailedException e) when (e.Status == 404) { return null; }
        catch (RequestFailedException e)
        { throw new FeedbackInboxTransientException($"The feedback key vault answered {e.Status}; the key is unavailable just now."); }
        catch (Exception e) when (e is HttpRequestException or IOException or TimeoutException)
        { throw new FeedbackInboxTransientException("The feedback key vault cannot be reached just now."); }
        if (secret.Properties.ContentType != FeedbackSecretKeyProvider.ContentType)
        {
            throw new InvalidOperationException($"The configured feedback key secret is not {FeedbackSecretKeyProvider.ContentType}.");
        }
        return secret.Value;
    };
}
