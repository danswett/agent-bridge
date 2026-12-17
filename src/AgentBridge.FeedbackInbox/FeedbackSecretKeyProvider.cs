using System.Buffers.Text;
using System.Security.Cryptography;

namespace AgentBridge.FeedbackInbox;

// The production recipient key's custody format (docs/feedback-custody.md): the secret named for a key id holds that key's 32-byte
// X25519 private key as canonical unpadded base64url text (content type x25519-raw-base64url). Reading the secret store is the
// worker binding's (readSecret); this maps the key id, decodes exactly that format and refuses anything else, never echoing the text.
public sealed class FeedbackSecretKeyProvider(IReadOnlyDictionary<string, string> secretNames,
    Func<string, CancellationToken, Task<string?>> readSecret) : IFeedbackPrivateKeyProvider
{
    public const string ContentType = "x25519-raw-base64url";

    public async Task<FeedbackPrivateKey> GetAsync(string keyId, CancellationToken cancellationToken)
    {
        // An envelope for a key id this worker does not hold is a bad envelope, not a key failure.
        if (!secretNames.TryGetValue(keyId, out var name)) { throw new FeedbackEnvelopeException("unknown-key"); }
        // Not there yet: the worker pauses and retries, the report staying pending. A malformed key is a configuration error and stops it.
        var text = await readSecret(name, cancellationToken)
            ?? throw new FeedbackInboxTransientException("The configured feedback recipient key is unavailable.");
        return new(Decode(text));
    }

    internal static byte[] Decode(string text)
    {
        var bytes = new byte[32];
        // Canonical only: exactly 43 base64url characters, no padding, whose last character's unused bits are zero.
        if (text.Length != 43 || !Base64Url.IsValid(text, out var length) || length != 32
            || !Base64Url.TryDecodeFromChars(text, bytes, out var written) || written != 32 || Base64Url.EncodeToString(bytes) != text)
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new InvalidOperationException("The configured feedback recipient key is invalid.");
        }
        return bytes;
    }
}