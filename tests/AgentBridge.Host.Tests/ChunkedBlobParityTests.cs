using System.Security.Cryptography;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

public sealed class ChunkedBlobParityTests
{
    const string Peer = "synthetic-sender";
    static readonly byte[] Key = Enumerable.Range(0, BlobFormat.KeyBytes).Select(i => (byte)i).ToArray();
    static readonly byte[] Id = Enumerable.Range(0, BlobFormat.IdBytes).Select(i => (byte)i).ToArray();

    sealed class Source(Func<Stream, CancellationToken, Task> fetch) : IBlobSource
    {
        public long MaxBytes { get; init; } = AttachmentLimits.BlobBytes;
        public TaskCompletionSource Forgotten { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task FetchAsync(BlobRef blob, long size, Stream output, Action<long> progress, CancellationToken cancellationToken)
        {
            try { await fetch(output, cancellationToken); }
            catch (BlobIntegrityException e) { throw new InvalidDataException(e.Message, e); }
        }
        public Task ForgetAsync(BlobRef blob) { Forgotten.SetResult(); return Task.CompletedTask; }
    }

    static byte[] FileBytes()
    {
        var bytes = new byte[5 * BlobFormat.Record + 13];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bytes, 0);
        return bytes;
    }

    static AttachmentStart Start(byte[] bytes, string name = "image.png") => new()
    {
        Attachment = Guid.NewGuid().ToString(),
        Name = name,
        Size = bytes.Length,
        Sha256 = Attachments.Base64Url(SHA256.HashData(bytes)),
        Blob = new BlobRef { Id = BlobFormat.Base64Url(Id) + ".synthetic.ticket", Key = BlobFormat.Base64Url(Key) },
    };

    static AttachmentStore Store(Fixture f, Source source) =>
        new(new AttachmentOptions { StagingRoot = Path.Combine(f.Root, "attachments") }, sweep: false, blobs: source);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_chunk_crossing_the_announced_size_is_rejected_whole(bool synchronous)
    {
        using var output = new MemoryStream();
        using var bounded = new BlobWriteStream(output, 3);
        bounded.WriteByte(1);
        byte[] chunk = [2, 3, 4];

        if (synchronous) { Assert.Throws<InvalidDataException>(() => bounded.Write(chunk)); }
        else { await Assert.ThrowsAsync<InvalidDataException>(() => bounded.WriteAsync(chunk).AsTask()); }

        Assert.Equal(new byte[] { 1 }, output.ToArray());
    }

    [Theory]
    [InlineData("byte")]
    [InlineData("array")]
    [InlineData("span")]
    [InlineData("async-array")]
    [InlineData("async-memory")]
    [InlineData("begin-write")]
    public async Task An_oversize_blob_write_is_refused_before_any_excess_byte_reaches_disk(string write)
    {
        var bytes = FileBytes();
        var excessWritten = false;
        long onDisk = -1;
        using var f = new Fixture();
        var incoming = Path.Combine(f.Root, "attachments", "incoming");
        var source = new Source(async (output, ct) =>
        {
            await output.WriteAsync(bytes, ct);
            byte[] excess = [1];
            try
            {
                switch (write)
                {
                    case "byte": output.WriteByte(1); break;
                    case "array": output.Write(excess, 0, 1); break;
                    case "span": output.Write(excess.AsSpan()); break;
                    case "async-array": await output.WriteAsync(excess, 0, 1, ct); break;
                    case "async-memory": await output.WriteAsync(excess.AsMemory(), ct); break;
                    case "begin-write": output.EndWrite(output.BeginWrite(excess, 0, 1, null, null)); break;
                }
                excessWritten = true;
            }
            catch (InvalidDataException)
            {
                // A throw alone does not prove the byte was kept off disk: a write-then-throw would
                // also throw, and the store's cleanup would then hide it. Measure the staging file first.
                await output.FlushAsync(ct);
                onDisk = new FileInfo(Assert.Single(Directory.GetFiles(incoming, "*.part"))).Length;
                throw;
            }
        });
        using var store = Store(f, source);
        var start = Start(bytes);
        store.Start(Peer, start);

        await source.Forgotten.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(excessWritten);
        Assert.Equal(bytes.Length, onDisk);
        Assert.Throws<InvalidOperationException>(() => store.Start(Peer, start));
        Assert.Empty(Directory.GetFiles(store.IncomingRoot));
        Assert.Null(store.Claim(Peer, [new AttachmentRef { Id = start.Attachment }]).Claim);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_tampered_or_missing_blob_chunk_leaves_nothing_claimable(bool missing)
    {
        var bytes = FileBytes();
        var stored = BlobFormat.Seal(bytes, Key, Id);
        var second = BlobFormat.Record + BlobFormat.Tag;
        if (missing) { stored = stored[..second]; }
        else { stored[second] ^= 1; }
        var source = new Source(async (output, ct) =>
        {
            await BlobFormat.OpenAsync(new MemoryStream(stored), bytes.Length, Key, Id, output, ct: ct);
        });
        using var f = new Fixture();
        using var store = Store(f, source);
        var start = Start(bytes);
        store.Start(Peer, start);

        await source.Forgotten.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Throws<InvalidOperationException>(() => store.Start(Peer, start));
        Assert.Equal(0, store.Count);
        Assert.Empty(Directory.GetFiles(store.IncomingRoot));
        Assert.Null(store.Claim(Peer, [new AttachmentRef { Id = start.Attachment }]).Claim);
    }

    [Fact]
    public void An_over_limit_blob_is_refused_before_fetching()
    {
        var bytes = FileBytes();
        var source = new Source((_, _) => throw new InvalidOperationException("must not fetch"))
        {
            MaxBytes = bytes.Length - 1,
        };
        using var f = new Fixture();
        using var store = Store(f, source);

        Assert.Throws<ArgumentException>(() => store.Start(Peer, Start(bytes)));
        Assert.Equal(0, store.Count);
        Assert.False(Directory.Exists(store.StagingRoot));
    }

    [Theory]
    [InlineData("image.png", false)]
    [InlineData("report.bin", false)]
    [InlineData("image.png", true)]
    public async Task Only_a_complete_blob_with_the_announced_hash_can_be_staged(string name, bool wrongHash)
    {
        var bytes = FileBytes();
        var stored = BlobFormat.Seal(bytes, Key, Id);
        var source = new Source(async (output, ct) =>
        {
            await BlobFormat.OpenAsync(new MemoryStream(stored), bytes.Length, Key, Id, output, ct: ct);
        })
        {
            MaxBytes = bytes.Length,
        };
        using var f = new Fixture();
        using var store = Store(f, source);
        var start = Start(bytes, name);
        if (wrongHash) { start = start with { Sha256 = Attachments.Base64Url(new byte[32]) }; }
        store.Start(Peer, start);

        await source.Forgotten.Task.WaitAsync(TimeSpan.FromSeconds(10));

        if (wrongHash)
        {
            Assert.Throws<InvalidOperationException>(() => store.Start(Peer, start));
            Assert.Empty(Directory.GetFiles(store.IncomingRoot));
            Assert.Null(store.Claim(Peer, [new AttachmentRef { Id = start.Attachment }]).Claim);
            return;
        }
        Assert.True(store.Start(Peer, start).Complete);
        var (claim, problem) = store.Claim(Peer, [new AttachmentRef { Id = start.Attachment }]);
        Assert.Null(problem);
        var path = Assert.Single(store.Stage(claim!));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        store.Consume(claim!);
        Assert.Empty(Directory.GetFiles(store.IncomingRoot));
    }
}
