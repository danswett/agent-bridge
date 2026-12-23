using System.Runtime.CompilerServices;
using AgentBridge.FeedbackInbox;
using Xunit;

namespace AgentBridge.FeedbackInbox.Tests;

// #6309: processed receipts are durable, idempotent, private and scoped to one feedback container.
public sealed class FileFeedbackProcessedReceiptsTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("feedback-receipts-").FullName;
    static readonly Uri Container = new("https://account.blob.core.windows.net/feedback");

    public void Dispose() => Directory.Delete(root, recursive: true);

    sealed class Blobs(params string[] names) : IFeedbackBlobReader
    {
        public async IAsyncEnumerable<string> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var name in names) { await Task.Yield(); yield return name; }
        }

        public Task<long?> GetSizeAsync(string bundleName, CancellationToken cancellationToken) => Task.FromResult<long?>(3);
        public Task<ReadOnlyMemory<byte>?> ReadAsync(string bundleName, long maximumBytes, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(new byte[] { 1, 2, 3 });
    }

    static async Task<List<string>> PendingAsync(IEncryptedFeedbackBundleSource source)
    {
        var pending = new List<string>();
        await foreach (var name in source.ListPendingAsync(CancellationToken.None)) { pending.Add(name); }
        return pending;
    }

    // A bundle marked processed stays processed across a restart (a new store over the same folder), and only for its container.
    [Fact]
    public async Task A_processed_bundle_stays_processed_across_a_restart_and_only_for_its_container()
    {
        await new FeedbackBlobSource(new Blobs("a", "b"), new FileFeedbackProcessedReceipts(root, Container)).MarkProcessedAsync("a", CancellationToken.None);

        Assert.Equal(["b"], await PendingAsync(new FeedbackBlobSource(new Blobs("a", "b"), new FileFeedbackProcessedReceipts(root, Container))));
        Assert.Equal(["b"], await PendingAsync(new FeedbackBlobSource(new Blobs("a", "b"),
            new FileFeedbackProcessedReceipts(root, new Uri("https://ACCOUNT.blob.core.windows.net/feedback/")))));
        Assert.Equal(["a", "b"], await PendingAsync(new FeedbackBlobSource(new Blobs("a", "b"),
            new FileFeedbackProcessedReceipts(root, new Uri("https://account.blob.core.windows.net/other")))));
    }

    // Recording again (a replay that got as far as its receipt) is success, and leaves one receipt; a receipt holds no
    // bundle name, only its hash.
    [Fact]
    public async Task Recording_a_receipt_again_is_idempotent_and_names_no_bundle()
    {
        var receipts = new FileFeedbackProcessedReceipts(root, Container);

        await receipts.RecordAsync("2026/12/14/bundle-secret-name", CancellationToken.None);
        await receipts.RecordAsync("2026/12/14/bundle-secret-name", CancellationToken.None);

        var file = Assert.Single(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
        Assert.EndsWith(".receipt", file);
        Assert.DoesNotContain("bundle-secret-name", file + File.ReadAllText(file));
        Assert.True(await receipts.ContainsAsync("2026/12/14/bundle-secret-name", CancellationToken.None));
        Assert.False(await receipts.ContainsAsync("2026/12/14/another", CancellationToken.None));
    }

    // #7449: a receipt left empty (a crash before its flush) does not count, and recording again repairs it, so the bundle
    // stops replaying on every poll.
    [Fact]
    public async Task An_empty_receipt_is_repaired_when_recorded_again()
    {
        var receipts = new FileFeedbackProcessedReceipts(root, Container);
        await receipts.RecordAsync("a", CancellationToken.None);
        var file = Assert.Single(Directory.GetFiles(root, "*.receipt", SearchOption.AllDirectories));
        File.WriteAllBytes(file, []);
        Assert.False(await receipts.ContainsAsync("a", CancellationToken.None));

        await receipts.RecordAsync("a", CancellationToken.None);

        Assert.True(await receipts.ContainsAsync("a", CancellationToken.None));
        Assert.Single(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
    }

    // The container's folder is the worker's alone: owner-only on Unix; on Windows, no inherited access and only this identity.
    [Fact]
    public async Task The_receipt_folder_is_private_to_the_worker()
    {
        await new FileFeedbackProcessedReceipts(root, Container).RecordAsync("a", CancellationToken.None);
        var folder = Assert.Single(Directory.GetDirectories(root));

        if (OperatingSystem.IsWindows())
        {
            var acl = new DirectoryInfo(folder).GetAccessControl();
            Assert.True(acl.AreAccessRulesProtected);
            var rule = Assert.Single(acl.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier))
                .Cast<System.Security.AccessControl.FileSystemAccessRule>());
            Assert.Equal(System.Security.Principal.WindowsIdentity.GetCurrent().User, rule.IdentityReference);
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder));
        }
    }

    // A container folder that already exists but is open to others is never trusted: nothing is read, written or locked.
    [Fact]
    public async Task A_receipt_folder_open_to_others_is_never_trusted()
    {
        var other = Directory.CreateTempSubdirectory("feedback-receipts-name-").FullName;
        try
        {
            await new FileFeedbackProcessedReceipts(other, Container).RecordAsync("a", CancellationToken.None);
            var name = Path.GetFileName(Assert.Single(Directory.GetDirectories(other)));
            var open = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            if (!OperatingSystem.IsWindows()) { File.SetUnixFileMode(open, (UnixFileMode)0b111_101_101); }
            var receipts = new FileFeedbackProcessedReceipts(root, Container);

            await Assert.ThrowsAsync<FeedbackInboxTransientException>(() => receipts.ContainsAsync("a", CancellationToken.None));
            await Assert.ThrowsAsync<FeedbackInboxTransientException>(() => receipts.RecordAsync("a", CancellationToken.None));
            Assert.Throws<FeedbackInboxTransientException>(receipts.TryTakeWriter);
            Assert.Empty(Directory.GetFiles(open));
        }
        finally { Directory.Delete(other, recursive: true); }
    }

    // #7449: privacy is checked on every use, not once. A folder made open to others after the first use is not trusted.
    [Fact]
    public async Task A_receipt_folder_made_open_after_first_use_is_no_longer_trusted()
    {
        var receipts = new FileFeedbackProcessedReceipts(root, Container);
        await receipts.RecordAsync("a", CancellationToken.None);
        Assert.True(await receipts.ContainsAsync("a", CancellationToken.None));
        var folder = Assert.Single(Directory.GetDirectories(root));
        Directory.Delete(folder, recursive: true);
        Directory.CreateDirectory(folder);
        if (!OperatingSystem.IsWindows()) { File.SetUnixFileMode(folder, (UnixFileMode)0b111_101_101); }

        await Assert.ThrowsAsync<FeedbackInboxTransientException>(() => receipts.ContainsAsync("a", CancellationToken.None));
        await Assert.ThrowsAsync<FeedbackInboxTransientException>(() => receipts.RecordAsync("b", CancellationToken.None));
        Assert.Throws<FeedbackInboxTransientException>(receipts.TryTakeWriter);
        Assert.Empty(Directory.GetFiles(folder));
    }

    // A lock that cannot be had for any reason but another worker holding it (here its folder cannot be made) is transient,
    // never a skip that looks like another writer.
    [Fact]
    public void A_writer_lock_that_cannot_be_had_is_transient()
    {
        var blocked = Path.Combine(root, "blocked");
        File.WriteAllText(blocked, "a file where the receipts root belongs");

        Assert.Throws<FeedbackInboxTransientException>(new FileFeedbackProcessedReceipts(blocked, Container).TryTakeWriter);
    }

    // A receipt that cannot be written is transient: the bundle stays pending for the next poll.
    [Fact]
    public async Task A_receipt_that_cannot_be_written_is_transient()
    {
        var receipts = new FileFeedbackProcessedReceipts(root, Container);
        await receipts.RecordAsync("first", CancellationToken.None);
        var folder = Assert.Single(Directory.GetDirectories(root));
        Directory.Delete(folder, recursive: true);
        File.WriteAllText(folder, "a file where the receipts folder belongs");

        await Assert.ThrowsAsync<FeedbackInboxTransientException>(() => receipts.RecordAsync("second", CancellationToken.None));
    }

    // One writer at a time: a second worker's lock waits until the first lets go.
    [Fact]
    public void One_inbox_worker_writes_at_a_time()
    {
        var first = new FileFeedbackProcessedReceipts(root, Container);
        var second = new FileFeedbackProcessedReceipts(root, Container);

        using (var held = first.TryTakeWriter())
        {
            Assert.NotNull(held);
            Assert.Null(second.TryTakeWriter());
        }
        using var after = second.TryTakeWriter();
        Assert.NotNull(after);
    }
}
