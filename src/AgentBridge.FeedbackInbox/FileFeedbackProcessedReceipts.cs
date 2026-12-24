using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace AgentBridge.FeedbackInbox;

// One inbox worker writes at a time (docs/feedback-inbox.md): a sweep goes ahead only while it holds this.
public interface IFeedbackInboxWriterLock
{
    // The lock until disposed, or null while another worker holds it.
    IDisposable? TryTakeWriter();
}

// #6309 (crash reports 1 of 4): the processed-receipt store. Durable (one file per bundle, flushed to disk and renamed
// into place), idempotent (a receipt already there is success), private (the folder is the worker's own; a receipt names
// a hash of the bundle and holds nothing decrypted) and scoped to one feedback container (a folder per container URI, so
// a worker pointed at another container sees none of these). The processor writes a receipt only after the private
// record and any public update have succeeded; a bundle replayed before its receipt is safe through those stores'
// idempotent upserts. I/O failures are transient: the bundle stays pending and the next poll retries it. The same folder
// holds the single-writer lock, and is created private to the worker's identity.
public sealed class FileFeedbackProcessedReceipts : IFeedbackProcessedReceipts, IFeedbackInboxWriterLock
{
    readonly string folder;

    public FileFeedbackProcessedReceipts(string root, Uri container)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        if (!container.IsAbsoluteUri) { throw new ArgumentException("The feedback container must be an absolute URI.", nameof(container)); }
        var scope = container.GetLeftPart(UriPartial.Path).TrimEnd('/').ToLowerInvariant();
        folder = Path.Combine(Path.GetFullPath(root), Hash(scope)[..32]);
    }

    static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    string ReceiptFor(string bundleName)
    {
        ArgumentException.ThrowIfNullOrEmpty(bundleName);
        return Path.Combine(folder, Hash(bundleName) + ".receipt");
    }

    public Task<bool> ContainsAsync(string bundleName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = ReceiptFor(bundleName);
        try
        {
            if (Directory.Exists(folder)) { CheckPrivate(); }
            return Task.FromResult(File.Exists(path) && new FileInfo(path).Length > 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw new FeedbackInboxTransientException("Feedback receipts are temporarily unreadable.", e); }
    }

    public Task RecordAsync(string bundleName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = ReceiptFor(bundleName);
        var staging = Path.Combine(folder, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            CreatePrivateFolder();
            CheckPrivate();
            // An empty receipt (cut short before its flush) does not count in ContainsAsync, so it is replaced here (#7449).
            var existing = new FileInfo(path);
            if (existing.Exists && existing.Length > 0) { return Task.CompletedTask; }
            using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(Encoding.UTF8.GetBytes(Hash(bundleName)));
                file.Flush(flushToDisk: true);
            }
            try { File.Move(staging, path, overwrite: existing.Exists); }
            catch (IOException) when (new FileInfo(path) is { Exists: true, Length: > 0 }) { }
            return Task.CompletedTask;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw new FeedbackInboxTransientException("A feedback receipt could not be written.", e); }
        finally
        {
            try { File.Delete(staging); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // The container's folder, created the worker's alone: owner-only (0700) on Unix; on Windows, an ACL that inherits
    // nothing and allows only this identity, inherited by every receipt in it. One already there must be just as private
    // (CheckPrivate) before any receipt in it is trusted or written.
    void CreatePrivateFolder()
    {
        if (Directory.Exists(folder)) { return; }
        Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
        if (OperatingSystem.IsWindows())
        {
            var me = WindowsIdentity.GetCurrent().User ?? throw new UnauthorizedAccessException("The worker's identity cannot be told.");
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(folder).Create(security);
        }
        else
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // Receipts others could read, or forge to hide a bundle, are never trusted: a folder that is not the worker's alone stops
    // the sweep (transient, so the worker keeps polling and says why) until someone makes it private. It is checked on every use,
    // never cached, so a folder made open or replaced later is caught too (#7449).
    void CheckPrivate()
    {
        bool alone;
        if (OperatingSystem.IsWindows()) { alone = WindowsAlone(folder); }
        else
        {
            const UnixFileMode others = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            alone = (File.GetUnixFileMode(folder) & others) == 0;
        }
        if (!alone)
        {
            throw new FeedbackInboxTransientException(
                "The feedback receipt folder is open to others; nothing is processed until only the inbox worker can use it.");
        }
    }

    static bool Held(IOException e) => OperatingSystem.IsWindows()
        ? e.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021)
        : e.HResult is 11 or 35;

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static bool WindowsAlone(string folder)
    {
        var me = WindowsIdentity.GetCurrent().User;
        var acl = new DirectoryInfo(folder).GetAccessControl();
        return me is not null && acl.AreAccessRulesProtected && acl.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().All(r => r.AccessControlType == AccessControlType.Deny || me.Equals(r.IdentityReference));
    }

    public IDisposable? TryTakeWriter()
    {
        try
        {
            CreatePrivateFolder();
            CheckPrivate();
            return new FileStream(Path.Combine(folder, ".writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        // Another worker holding it (a sharing or lock violation on Windows; flock's EWOULDBLOCK elsewhere) is the one skip;
        // anything else (a folder or volume gone, no access) is transient, so the worker retries on its next poll.
        catch (IOException e) when (Held(e)) { return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw new FeedbackInboxTransientException("The feedback inbox's writer lock is temporarily unavailable.", e); }
    }
}
