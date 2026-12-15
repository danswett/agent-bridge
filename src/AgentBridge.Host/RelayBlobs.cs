using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// The blob store as the host reaches it: through whichever relay connection it has now
// (Attach is called on every connect and disconnect). It asks the relay for a read URL, which
// it follows only to Azure Storage or the relay itself, opens the blob as it streams in
// (BlobFormat), and deletes it once the store has checked the file's hash.
public sealed class RelayBlobs : IBlobSource, Lite.ILiteBlobs, IDisposable
{
    readonly HttpClient http = BlobHttp.CreateClient();
    RelayClient? relay;

    public void Attach(RelayClient? connection) => Volatile.Write(ref relay, connection);

    static long Limit(RelayClient? connection) => connection is { BlobMaxBytes: > 0 } r
        ? Math.Min(AttachmentLimits.BlobBytes, BlobFormat.MaxPlain(r.BlobMaxBytes)) : 0;

    public long MaxBytes => Limit(Volatile.Read(ref relay));

    public async Task FetchAsync(BlobRef blob, long size, Stream output, Action<long> progress, CancellationToken cancellationToken)
    {
        var r = Volatile.Read(ref relay) ?? throw new IOException("the host is not connected to the relay");
        if (size > Limit(r)) { throw new BlobRefusedException("too-large"); }
        var key = BlobFormat.FromBase64Url(blob.Key) ?? throw new InvalidDataException("the blob's key is not base64url");
        // A whole 100 MB fetch is seconds on a desktop's link; the bound stops a stalled
        // transfer from holding a fetch slot for ever.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(20));
        try { await BlobTransfer.ReceiveAsync(r, http, blob.Id, key, size, output, progress, limit.Token); }
        catch (BlobIntegrityException e) { throw new InvalidDataException(e.Message, e); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new TimeoutException("fetching the blob took over 20 minutes"); }
    }

    // Agent attachments, slice S2: seals the file at path into the store for the host `to`, as a session transfer is sealed. A file
    // that is no longer the one hashed is deleted from the store again and refused.
    public async Task<BlobRef> PutAsync(string to, string path, string sha256, CancellationToken ct)
    {
        var r = Volatile.Read(ref relay) ?? throw new IOException("the host is not connected to the relay");
        var sent = await BlobTransfer.SendFileAsync(r, http, to, path, ct);
        if (Attachments.Base64Url(sent.Sha256) != sha256 || sent.Size > Limit(r))
        {
            try { await r.BlobDeleteAsync(sent.Blob, CancellationToken.None); }
            catch (Exception e) when (e is not OutOfMemoryException) { }
            throw new ArgumentException($"{Path.GetFileName(path)} changed while it was read; send it again");
        }
        return new BlobRef { Id = sent.Blob, Key = Attachments.Base64Url(sent.Key) };
    }

    public async Task ForgetAsync(BlobRef blob)
    {
        if (Volatile.Read(ref relay) is { } r) { await r.BlobDeleteAsync(blob.Id); }
    }

    public void Dispose() => http.Dispose();
}
