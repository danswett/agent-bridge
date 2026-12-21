using System.Text;
using AgentBridge.FeedbackInbox;
using NSec.Cryptography;
using Xunit;
using Envelope = AgentBridge.FeedbackEnvelope.FeedbackEnvelopeV1;

// The run-once sweep (docs/feedback-inbox.md "Run once"): only the recorded key, read as custody stores it, opens a bundle; a bundle is
// filed privately; the output is one fixed line that never carries what was decrypted.
public sealed class FeedbackInboxRunOnceTests
{
    const string KeyId = "fb-test-2026-12", Secret = "feedback-recipient-fb-test-2026-12", Version = "0123456789abcdef0123456789abcdef";
    const string Canary = "canary: private words 7f3c";
    static readonly Uri Container = new("https://store.blob.core.windows.net/feedback"), Vault = new("https://vault.vault.azure.net/");

    readonly Key recipient = Key.Create(KeyAgreementAlgorithm.X25519, new() { ExportPolicy = KeyExportPolicies.AllowPlaintextExport });
    readonly Blobs blobs = new();
    readonly Store store = new();
    readonly StringWriter output = new();

    string Public(Key key) => B64(key.PublicKey.Export(KeyBlobFormat.RawPublicKey));
    string Private => B64(recipient.Export(KeyBlobFormat.RawPrivateKey));
    static string B64(byte[] bytes) => System.Buffers.Text.Base64Url.EncodeToString(bytes);
    FeedbackInboxRunOnce.Settings Settings(string? publicKey = null) =>
        new(Container, Vault, KeyId, Secret, Version, publicKey ?? Public(recipient));

    void Sealed(string name) => blobs.Items[name] = Envelope.Seal(Encoding.UTF8.GetBytes(Canary), KeyId,
        recipient.PublicKey.Export(KeyBlobFormat.RawPublicKey), new byte[16]);

    Task<int> Run(FeedbackInboxRunOnce.VaultSecret? secret, string? publicKey = null, List<(string, string?)>? reads = null) =>
        FeedbackInboxRunOnce.RunAsync(Settings(publicKey), blobs, (name, version, _) => { reads?.Add((name, version)); return Task.FromResult(secret); },
            store, output);

    FeedbackInboxRunOnce.VaultSecret Custody => new(Private, FeedbackSecretKeyProvider.ContentType);

    [Fact]
    public async Task A_bundle_sealed_to_the_recorded_key_is_filed_privately_and_nothing_decrypted_is_printed()
    {
        Sealed("bundle-1");
        var reads = new List<(string, string?)>();
        Assert.Equal(FeedbackInboxRunOnce.Done, await Run(Custody, reads: reads));
        Assert.Equal((Secret, (string?)Version), Assert.Single(reads));
        var record = Assert.Single(store.Unclassified);
        Assert.Equal(("bundle-1", Canary), (record.BundleName, record.PrivateContent));
        Assert.Equal("feedback inbox: sweep complete", output.ToString().Trim());
        Assert.DoesNotContain("canary", output.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("other public key")]
    [InlineData("wrong content type")]
    [InlineData("not canonical")]
    public async Task Any_key_but_the_recorded_one_in_its_custody_format_stops_the_run_before_anything_is_filed(string why)
    {
        Sealed("bundle-1");
        using var other = Key.Create(KeyAgreementAlgorithm.X25519);
        var code = why switch
        {
            "other public key" => await Run(Custody, Public(other)),
            "wrong content type" => await Run(Custody with { ContentType = "text/plain" }),
            _ => await Run(Custody with { Value = Private + "\n" }),
        };
        Assert.Equal(FeedbackInboxRunOnce.Failed, code);
        Assert.Equal(0, blobs.Lists);
        Assert.Empty(store.Unclassified);
        Assert.Equal("feedback inbox: failed (InvalidOperationException)", output.ToString().Trim());
    }

    [Theory]
    [InlineData("other public key")]
    [InlineData("wrong content type")]
    public async Task A_wrong_key_fails_the_run_even_over_an_empty_container_and_before_any_bundle_is_listed(string why)
    {
        using var other = Key.Create(KeyAgreementAlgorithm.X25519);
        var code = why == "other public key" ? await Run(Custody, Public(other)) : await Run(Custody with { ContentType = "text/plain" });
        Assert.Equal(FeedbackInboxRunOnce.Failed, code);
        Assert.Equal(0, blobs.Lists);
        Assert.Empty(store.Unclassified);
        Assert.Equal("feedback inbox: failed (InvalidOperationException)", output.ToString().Trim());
    }

    [Fact]
    public async Task The_key_is_checked_over_an_empty_container_and_read_once_for_a_run_of_several_bundles()
    {
        var reads = new List<(string, string?)>();
        Assert.Equal(FeedbackInboxRunOnce.Done, await Run(Custody, reads: reads));
        Assert.Equal((Secret, (string?)Version), Assert.Single(reads));
        Assert.Equal("feedback inbox: sweep complete", output.ToString().Trim());

        reads.Clear();
        Sealed("bundle-1");
        Sealed("bundle-2");
        Assert.Equal(FeedbackInboxRunOnce.Done, await Run(Custody, reads: reads));
        Assert.Single(reads);
        Assert.Equal(new[] { "bundle-1", "bundle-2" }, store.Unclassified.Select(r => r.BundleName).Order());
        Assert.All(store.Unclassified, r => Assert.Equal(Canary, r.PrivateContent));
    }

    // #8429: the one key read serves only the configured key id. A bundle sealed to the recorded public key under any other id is
    // refused as an invalid envelope, with nothing decrypted and no second secret read.
    [Fact]
    public async Task A_bundle_under_another_key_id_is_an_invalid_envelope_even_when_sealed_to_the_recorded_key()
    {
        blobs.Items["bundle-1"] = Envelope.Seal(Encoding.UTF8.GetBytes(Canary), "fb-unconfigured", recipient.PublicKey.Export(KeyBlobFormat.RawPublicKey), new byte[16]);
        var reads = new List<(string, string?)>();
        Assert.Equal(FeedbackInboxRunOnce.Done, await Run(Custody, reads: reads));
        Assert.Equal((Secret, (string?)Version), Assert.Single(reads));
        var record = Assert.Single(store.Unclassified);
        Assert.Equal(("bundle-1", "invalid-envelope", (string?)null), (record.BundleName, record.UnclassifiedReason, record.PrivateContent));
        Assert.DoesNotContain("canary", output.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_missing_key_retries_and_a_public_repository_pauses_with_nothing_filed()
    {
        Sealed("bundle-1");
        Assert.Equal(FeedbackInboxRunOnce.Retry, await Run(null));
        store.Private = false;
        Assert.Equal(FeedbackInboxRunOnce.Paused, await Run(Custody));
        Assert.Empty(store.Unclassified);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(404)]
    [InlineData(429)]
    [InlineData(503)]
    public async Task A_missing_key_or_a_throttled_or_unreachable_vault_retries(int status)
    {
        Sealed("bundle-1");
        Assert.Equal(FeedbackInboxRunOnce.Retry, await Failing(new Azure.RequestFailedException(status, "vault said no")));
        Assert.Empty(store.Unclassified);
    }

    [Fact]
    public async Task A_vault_that_denies_the_worker_the_key_is_a_configuration_error_named_without_vault_details()
    {
        Sealed("bundle-1");
        var denied = new Azure.RequestFailedException(403, $"Forbidden: {Vault}secrets/{Secret} tenant 11111111-2222-3333-4444-555555555555");
        Assert.Equal(FeedbackInboxRunOnce.Denied, await Failing(denied));
        Assert.Empty(store.Unclassified);
        Assert.Equal("feedback inbox: denied, this worker's identity may not read the recipient key; grant it access (not retried)",
            output.ToString().Trim());
    }

    Task<int> Failing(Exception error) =>
        FeedbackInboxRunOnce.RunAsync(Settings(), blobs, (_, _, _) => Task.FromException<FeedbackInboxRunOnce.VaultSecret?>(error), store, output);

    [Fact]
    public void Only_https_endpoints_and_the_custody_names_parse()
    {
        string[] good = ["--container", Container.ToString(), "--vault", Vault.ToString(), "--key", KeyId, "--secret", Secret,
            "--public-key", Public(recipient)];
        Assert.Equal(Settings() with { SecretVersion = null }, FeedbackInboxRunOnce.Parse(good));
        Assert.Equal(Version, FeedbackInboxRunOnce.Parse([.. good, "--secret-version", Version])!.SecretVersion);
        Assert.Null(FeedbackInboxRunOnce.Parse([.. good[..2], "--vault", "http://vault.vault.azure.net/", .. good[4..]]));
        Assert.Null(FeedbackInboxRunOnce.Parse([.. good, "--secret-version", "latest"]));
        Assert.Null(FeedbackInboxRunOnce.Parse([.. good[..^1], Public(recipient) + "="]));
        Assert.Null(FeedbackInboxRunOnce.Parse([.. good, "--key", KeyId]));
        Assert.Null(FeedbackInboxRunOnce.Parse(good[..^2]));
    }

    sealed class Blobs : IFeedbackBlobReader
    {
        public readonly Dictionary<string, byte[]> Items = [];
        public int Lists;
        public async IAsyncEnumerable<string> ListAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            Lists++;
            await Task.Yield();
            foreach (var name in Items.Keys) { yield return name; }
        }
        public Task<long?> GetSizeAsync(string name, CancellationToken ct) => Task.FromResult<long?>(Items.TryGetValue(name, out var b) ? b.Length : null);
        public Task<ReadOnlyMemory<byte>?> ReadAsync(string name, long max, CancellationToken ct) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(Items.TryGetValue(name, out var b) ? b : null);
    }

    sealed class Store : IFeedbackPrivateStore
    {
        public bool? Private = true;
        public readonly List<FeedbackPrivateRecord> Unclassified = [];
        public Task<bool?> ConfirmRepositoryPrivateAsync(CancellationToken ct) => Task.FromResult(Private);
        public Task UpsertClassifiedAsync(string fingerprint, FeedbackPrivateRecord record, CancellationToken ct) => throw new InvalidOperationException("classified");
        public Task StoreUnclassifiedAsync(FeedbackPrivateRecord record, CancellationToken ct) { Unclassified.Add(record); return Task.CompletedTask; }
        public Task LinkPublicIssueAsync(string fingerprint, PublicFeedbackIssueReference issue, CancellationToken ct) => throw new InvalidOperationException("public");
    }
}
