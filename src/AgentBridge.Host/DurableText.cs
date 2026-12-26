using System.Text;

namespace AgentBridge.Host;

// #7809: config.json was written beside and moved over, but the temporary file was never flushed. A rename can reach
// disk before the data it names, so a power cut shortly after a Settings change could leave config.json empty or
// zero-filled: the host then starts read-only with launching off, and Settings refuses to edit a file that is not JSON.
// The launch request store and the restore record flush before their rename for the same reason.
internal static class DurableText
{
    // open: a test's recording stream (as HostEnrollmentTests does); the file's own otherwise.
    internal static void Replace(string temp, string path, string text, Func<string, FileStream>? open = null)
    {
        using (var stream = open?.Invoke(temp) ?? new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(new UTF8Encoding(false).GetBytes(text)); // as File.WriteAllText wrote it: UTF-8, no mark
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }
}
