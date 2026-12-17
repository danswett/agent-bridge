using System.Security.Cryptography;
using Azure;
using System.Text.RegularExpressions;
using NSec.Cryptography;

namespace AgentBridge.FeedbackInbox;

// One sweep of the beta feedback inbox (owner P0 ruling, Dec 14; docs/feedback-inbox.md "Run once"). A scheduled workflow in the
// private slipgates-feedback repository runs it: the blobs in the prod container are decrypted with the one recorded recipient key
// and filed as private issues; nothing is public. The key is read at the named secret (and version, when given), must carry the
// custody content type and must derive the recorded public key, or nothing is processed. Without receipts every run reads every
// stored bundle again; the private store is idempotent per bundle. Output is one fixed line: never decrypted content, a key or an
// exception message.
public static partial class FeedbackInboxRunOnce
{
    public const int Done = 0, Failed = 1, Usage = 2, Paused = 3, Retry = 4, Denied = 5;
    public const string UsageText = "feedback-inbox-run --container <https container URL> --vault <https vault URL> --key <key id> "
        + "--secret <secret name> [--secret-version <32 hex>] --public-key <base64url X25519 public key>; GITHUB_TOKEN in the environment";

    public sealed record Settings(Uri Container, Uri Vault, string KeyId, string SecretName, string? SecretVersion, string PublicKey);
    public sealed record VaultSecret(string Value, string? ContentType);

    public static Settings? Parse(IReadOnlyList<string> args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i += 2)
        {
            if (args[i] is not ("--container" or "--vault" or "--key" or "--secret" or "--secret-version" or "--public-key")
                || i + 1 >= args.Count || !values.TryAdd(args[i], args[i + 1])) { return null; }
        }
        var version = values.GetValueOrDefault("--secret-version");
        return Https(values.GetValueOrDefault("--container")) is { } container && Https(values.GetValueOrDefault("--vault")) is { } vault
            && values.GetValueOrDefault("--key") is { } key && KeyIdPattern().IsMatch(key)
            && values.GetValueOrDefault("--secret") is { } secret && SecretPattern().IsMatch(secret)
            && (version is null || VersionPattern().IsMatch(version))
            && values.GetValueOrDefault("--public-key") is { } publicKey && Canonical(publicKey)
            ? new(container, vault, key, secret, version, publicKey) : null;
    }

    public static async Task<int> RunAsync(Settings settings, IFeedbackBlobReader blobs,
        Func<string, string?, CancellationToken, Task<VaultSecret?>> readSecret, IFeedbackPrivateStore privateStore, TextWriter output,
        CancellationToken cancellationToken = default)
    {
        var secrets = new FeedbackSecretKeyProvider(new Dictionary<string, string> { [settings.KeyId] = settings.SecretName }, async (name, ct) =>
        {
            VaultSecret? secret;
            try { secret = await readSecret(name, settings.SecretVersion, ct); }
            catch (RequestFailedException e) when (e.Status == 404) { secret = null; }
            // Denied stays denied until someone grants access, so it is a configuration error, never a retry.
            catch (RequestFailedException e) when (e.Status == 403) { throw new KeyAccessDeniedException(e); }
            catch (RequestFailedException e) { throw new FeedbackInboxTransientException("The feedback recipient key could not be read.", e); }
            if (secret is null) { return null; }
            return secret.ContentType == FeedbackSecretKeyProvider.ContentType ? secret.Value
                : throw new InvalidOperationException("The configured feedback recipient key is invalid.");
        });
        var keys = new PinnedKeys(secrets, FeedbackSecretKeyProvider.Decode(settings.PublicKey));
        var processor = new FeedbackInboxProcessor(new() { Enabled = true }, new FeedbackBlobSource(blobs, NoReceipts.Instance), keys,
            new FeedbackEnvelopeV1Decryptor(), privateStore, NoPublicIssues.Instance);
        try
        {
            await processor.ProcessAsync(cancellationToken);
            output.WriteLine("feedback inbox: sweep complete");
            return Done;
        }
        catch (FeedbackInboxRepositoryNotPrivateException)
        {
            output.WriteLine("feedback inbox: paused, the private repository is public; nothing was read");
            return Paused;
        }
        catch (FeedbackInboxTransientException)
        {
            output.WriteLine("feedback inbox: unavailable for now; pending bundles are retried at the next run");
            return Retry;
        }
        catch (KeyAccessDeniedException)
        {
            output.WriteLine("feedback inbox: denied, this worker's identity may not read the recipient key; grant it access (not retried)");
            return Denied;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            output.WriteLine($"feedback inbox: failed ({e.GetType().Name})");
            return Failed;
        }
    }

    static Uri? Https(string? text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Query.Length == 0 && uri.UserInfo.Length == 0 ? uri : null;

    static bool Canonical(string publicKey)
    {
        try { CryptographicOperations.ZeroMemory(FeedbackSecretKeyProvider.Decode(publicKey)); return true; }
        catch (InvalidOperationException) { return false; }
    }

    // The key read must be the one whose public half was recorded (docs/feedback-custody.md): any other key stops the run.
    sealed class PinnedKeys(IFeedbackPrivateKeyProvider inner, byte[] expected) : IFeedbackPrivateKeyProvider
    {
        public async Task<FeedbackPrivateKey> GetAsync(string keyId, CancellationToken cancellationToken)
        {
            var key = await inner.GetAsync(keyId, cancellationToken);
            try
            {
                using var imported = Key.Import(KeyAgreementAlgorithm.X25519, key.Bytes, KeyBlobFormat.RawPrivateKey);
                if (CryptographicOperations.FixedTimeEquals(imported.PublicKey.Export(KeyBlobFormat.RawPublicKey), expected)) { return key; }
            }
            catch (FormatException) { }
            key.Dispose();
            throw new InvalidOperationException("The configured feedback recipient key does not match its recorded public key.");
        }
    }

    sealed class KeyAccessDeniedException(Exception inner) : Exception("Access to the feedback recipient key was denied.", inner);

    // No receipts for beta: every run lists every bundle, and the private store files each one once.
    sealed class NoReceipts : IFeedbackProcessedReceipts
    {
        public static readonly NoReceipts Instance = new();
        public Task<bool> ContainsAsync(string bundleName, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task RecordAsync(string bundleName, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // The public issue store is deferred by the ruling. Client v1 carries no public classification, so nothing reaches it; if
    // something did, it is filed privately and nothing public is created.
    sealed class NoPublicIssues : IPublicFeedbackIssueStore
    {
        public static readonly NoPublicIssues Instance = new();
        public Task<PublicFeedbackIssueReference?> UpsertAsync(PublicFeedbackIssue issue, int maxNewIssuesPerHour, CancellationToken cancellationToken) =>
            Task.FromResult<PublicFeedbackIssueReference?>(null);
    }

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyIdPattern();
    [GeneratedRegex(@"\A[0-9A-Za-z-]{1,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SecretPattern();
    [GeneratedRegex(@"\A[0-9a-f]{32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();
}
