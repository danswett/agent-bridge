using System.Buffers.Text;
using AgentBridge.FeedbackInbox;
using Xunit;

// The production key's custody format (docs/feedback-custody.md): canonical unpadded base64url of the 32-byte X25519 private key.
public sealed class FeedbackSecretKeyProviderTests
{
    const string KeyId = "fb-prod-2026-12", Secret = "feedback-recipient-fb-prod-2026-12";

    static FeedbackSecretKeyProvider Provider(string? text) =>
        new(new Dictionary<string, string> { [KeyId] = Secret }, (name, _) => Task.FromResult(name == Secret ? text : null));

    [Fact]
    public async Task The_secret_text_decodes_to_the_32_key_bytes()
    {
        var key = new byte[32];
        Random.Shared.NextBytes(key);
        using var found = await Provider(Base64Url.EncodeToString(key)).GetAsync(KeyId, default);
        Assert.Equal(key, found.Bytes.ToArray());
    }

    public static TheoryData<string> NotTheFormat => new()
    {
        Base64Url.EncodeToString(new byte[32]) + "=",                        // padded
        Convert.ToBase64String(Enumerable.Repeat((byte)0xfb, 32).ToArray()), // standard base64 alphabet
        Base64Url.EncodeToString(new byte[31]),                               // too short
        Base64Url.EncodeToString(new byte[33]),                               // too long
        Base64Url.EncodeToString(new byte[32])[..42] + "B",                   // non-canonical trailing bits
        Convert.ToHexString(new byte[32]),                                    // hex
        Base64Url.EncodeToString(new byte[32]) + "\n",                       // a trailing newline (store the value without one)
        "",
    };

    [Theory, MemberData(nameof(NotTheFormat))]
    public async Task Anything_but_canonical_unpadded_base64url_of_32_bytes_is_refused_without_echoing_it(string text)
    {
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Provider(text).GetAsync(KeyId, default));
        Assert.Equal("The configured feedback recipient key is invalid.", refused.Message);
    }

    [Fact]
    public async Task An_unknown_key_id_is_a_bad_envelope_and_a_missing_secret_is_unavailable()
    {
        Assert.Equal("unknown-key", (await Assert.ThrowsAsync<FeedbackEnvelopeException>(() => Provider("x").GetAsync("fb-other", default))).Message);
        Assert.Equal("The configured feedback recipient key is unavailable.",
            (await Assert.ThrowsAsync<FeedbackInboxTransientException>(() => Provider(null).GetAsync(KeyId, default))).Message);
    }
}