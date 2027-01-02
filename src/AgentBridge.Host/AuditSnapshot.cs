using Microsoft.Win32.SafeHandles;

namespace AgentBridge.Host;

// The audit folder as one reader saw it at one instant (Eng audit-cost slice B). It is taken under the folder lock, which is
// then released, so a long parse or hash never holds the lock a writer waits two seconds for. Each day file stays open at the
// length it had then: writers only append to a day, and retention, compaction and rotation delete or rename one, which an
// open handle outlives, so every byte read is the byte that was there. Heads and markers are small and copied. A reader
// therefore sees one earlier, consistent state, never a mix, exactly as it did while it held the lock.
internal sealed class AuditSnapshot : IDisposable
{
    // As Directory.EnumerateFiles patterns and File.Exists: case-insensitive names on Windows.
    internal static readonly StringComparison Names = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    static readonly string[] Copied = ["agents.head", "launches.head", "compaction.pending", "rotation.pending"];
    readonly Dictionary<string, (SafeFileHandle Handle, long Length)> days = new(StringComparer.FromComparison(Names));
    readonly Dictionary<string, byte[]> copies = new(StringComparer.FromComparison(Names));
    internal string Folder { get; }
    AuditSnapshot(string folder) => Folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    // shared: the reader's lock; false: the writer's, for a folder no writer has locked yet; null: the caller holds one.
    internal static AuditSnapshot Capture(string folder, bool? shared, AuditLockTiming? timing = null)
    {
        using var held = shared is { } read ? AgentAuditLog.Lock(folder, read, timing) : null;
        var snapshot = new AuditSnapshot(folder);
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".jsonl", Names))
                {
                    // Share delete: retention, compaction and rotation must still delete or rename the day this reader holds.
                    var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    snapshot.days[name] = (handle, RandomAccess.GetLength(handle));
                }
                else if (Copied.Any(c => c.Equals(name, Names))) { snapshot.copies[name] = File.ReadAllBytes(file); }
            }
            return snapshot;
        }
        catch { snapshot.Dispose(); throw; }
    }

    internal IEnumerable<string> Days => days.Keys;
    internal SafeFileHandle? Handle(string name) => days.TryGetValue(name, out var day) ? day.Handle : null;
    internal bool Exists(string name) => days.ContainsKey(name) || copies.ContainsKey(name);
    internal long Length(string name) => days.TryGetValue(name, out var day) ? day.Length
        : copies.TryGetValue(name, out var bytes) ? bytes.Length : throw new FileNotFoundException("not in the audit snapshot", name);
    internal Stream Open(string name) => days.TryGetValue(name, out var day) ? new BufferedStream(new Held(day.Handle, day.Length), 65536)
        : copies.TryGetValue(name, out var bytes) ? new MemoryStream(bytes, writable: false)
        : throw new FileNotFoundException("not in the audit snapshot", name);
    // The name of a path directly in this folder; null for any other path (a retired stream is read from disk).
    internal string? NameOf(string path)
    {
        var full = Path.GetFullPath(path);
        return string.Equals(Path.GetDirectoryName(full), Folder, Names) ? Path.GetFileName(full) : null;
    }

    public void Dispose() { foreach (var (handle, _) in days.Values) { handle.Dispose(); } days.Clear(); }

    // A day as it was: positional reads of the held handle, ending at the captured length.
    sealed class Held(SafeFileHandle handle, long length) : Stream
    {
        long position;
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (position >= length || buffer.IsEmpty) { return 0; }
            var read = RandomAccess.Read(handle, buffer[..(int)Math.Min(buffer.Length, length - position)], position);
            position += read;
            return read;
        }
        public override long Seek(long offset, SeekOrigin origin)
        {
            var target = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => position + offset, _ => length + offset };
            if (target < 0) { throw new IOException("An attempt was made to move the position before the beginning of the stream."); }
            return position = target;
        }
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => position; set => Seek(value, SeekOrigin.Begin); }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
