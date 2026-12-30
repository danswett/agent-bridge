using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace AgentBridge.Quality;

/// <summary>
/// The CI cluster detector's artifact reading (quality/README.md §5, "CI clusters"): a downloaded test-hang or coverage
/// artifact is untrusted, so every read is bounded. An artifact listed or downloaded over <see cref="MaxArtifactBytes"/>
/// is refused; only its .trx entries are read, in memory and streamed through XmlReader (no DTDs, no resolver), at most
/// <see cref="MaxEntries"/> entries, each inflating to at most <see cref="MaxEntryBytes"/> and the invocation to at most
/// <see cref="MaxTotalBytes"/>. Each test keeps its worst outcome. Plain and Cell make untrusted text safe for the console
/// and a markdown table.
/// </summary>
static partial class CiClusterTrx
{
    internal const int MaxEntries = 200;
    internal const long MaxArtifactBytes = 25L << 20, MaxEntryBytes = 50L << 20, MaxTotalBytes = 100L << 20;
    const string Trx = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    /// <summary>
    /// An artifact's outcomes: refused when it lists or downloads over <see cref="MaxArtifactBytes"/>, or, when
    /// <paramref name="withheld"/>, when it holds a NotPublished marker.
    /// </summary>
    internal static Dictionary<string, string> Read(long listedBytes, Func<byte[]> download, StrongBox<long> inflated, bool withheld = false, Dictionary<string, string>? firstLines = null)
    {
        if (listedBytes > MaxArtifactBytes) throw new InvalidDataException($"it lists {listedBytes} bytes, over {MaxArtifactBytes}");
        var zip = download();
        if (zip.LongLength > MaxArtifactBytes) throw new InvalidDataException($"the download is over {MaxArtifactBytes} bytes");
        return Outcomes(zip, inflated, withheld, firstLines);
    }

    static int Rank(string? outcome) => outcome switch { null => 0, "Passed" => 1, "Failed" => 3, _ => 2 };
    internal static string Worse(string? a, string b) => Rank(a) >= Rank(b) ? a! : b;

    internal static Dictionary<string, string> Outcomes(byte[] zip) => Outcomes(zip, new StrongBox<long>());

    /// <summary>
    /// Each test's worst outcome across a zip's .trx entries: Passed, Failed, or another non-green outcome (Timeout,
    /// Error, Aborted...); NotExecuted is ignored. Too many entries, or too many inflated bytes, throws. When
    /// <paramref name="withheld"/>, a TRX stage-ci-diagnostics refused to publish throws too: a <c>not-published-N.trx</c>
    /// entry, or any .trx whose root is <c>&lt;NotPublished /&gt;</c>. That check reads through the same bounded,
    /// charged stream, so it can't inflate past the shared budget. With <paramref name="firstLines"/>, each failed test's
    /// first non-blank error message line too.
    /// </summary>
    internal static Dictionary<string, string> Outcomes(byte[] zip, StrongBox<long> inflated, bool withheld = false, Dictionary<string, string>? firstLines = null)
    {
        var outcomes = new Dictionary<string, string>(StringComparer.Ordinal);
        using var archive = new ZipArchive(new MemoryStream(zip, writable: false), ZipArchiveMode.Read);
        if (archive.Entries.Count > MaxEntries) throw new InvalidDataException($"the zip has over {MaxEntries} entries");
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxEntryBytes };
        foreach (var entry in archive.Entries.Where(e => e.FullName.EndsWith(".trx", StringComparison.OrdinalIgnoreCase)))
        {
            if (withheld && Path.GetFileName(entry.FullName).StartsWith("not-published-", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"it holds {entry.FullName}, a TRX withheld as NotPublished");
            using var reader = XmlReader.Create(new Bounded(entry.Open(), inflated), settings);
            var root = true;
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (root && withheld && reader.LocalName == "NotPublished") throw new InvalidDataException($"{entry.FullName} is a NotPublished marker");
                root = false;
                if (reader.LocalName != "UnitTestResult" || reader.NamespaceURI != Trx) continue;
                var (name, outcome) = (reader.GetAttribute("testName") ?? "", reader.GetAttribute("outcome") ?? "");
                if (name.Length > 0 && outcome is not ("" or "NotExecuted")) outcomes[name] = Worse(outcomes.GetValueOrDefault(name), outcome);
                if (outcome != "Failed" || name.Length == 0 || firstLines is null || firstLines.ContainsKey(name) || reader.IsEmptyElement) continue;
                using var result = reader.ReadSubtree();
                while (result.Read())
                    if (result.NodeType == XmlNodeType.Element && result.LocalName == "Message" && result.NamespaceURI == Trx)
                    {
                        if (result.ReadElementContentAsString().Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) is { } line) firstLines[name] = line;
                        break;
                    }
            }
        }
        return outcomes;
    }

    sealed class Bounded(Stream inner, StrongBox<long> total) : Stream
    {
        long read;
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, count);
            read += n;
            total.Value += n;
            if (read > MaxEntryBytes || total.Value > MaxTotalBytes)
                throw new InvalidDataException($"a TRX entry inflates past {MaxEntryBytes} bytes, or this run's past {MaxTotalBytes}");
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }

    internal const int MaxStderrBytes = 64 << 10;
    internal static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(2);

    /// <summary>gh's binary answer for an API path, through <see cref="Drain"/>'s byte, stderr and time bounds.</summary>
    internal static byte[] Download(string path) => Gh(["api", path], path);

    /// <summary>gh's text answer for a metadata read (<c>gh api ...</c>), through the same bounds, so a stalled read can't hang the command.</summary>
    internal static string Api(IReadOnlyList<string> args) => Encoding.UTF8.GetString(Gh(args, args.Count > 1 ? args[1] : ""));

    static byte[] Gh(IReadOnlyList<string> args, string path)
    {
        var start = new ProcessStartInfo("gh") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Couldn't start gh.");
        void Kill() { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } }
        try { return Drain(process.StandardOutput.BaseStream, process.StandardError.BaseStream, DownloadTimeout, Kill, () => { process.WaitForExit(); return process.ExitCode; }, path); }
        finally { Kill(); }
    }

    /// <summary>
    /// A child's stdout, up to <see cref="MaxArtifactBytes"/>, with its stderr drained at the same time and at most
    /// <see cref="MaxStderrBytes"/> of it kept. Past the byte cap or <paramref name="timeout"/> the child is killed (its whole
    /// tree) and the read throws; a nonzero exit throws with the start of its stderr.
    /// </summary>
    internal static byte[] Drain(Stream stdout, Stream stderr, TimeSpan timeout, Action kill, Func<int> exit, string path)
    {
        var error = Task.Run(() =>
        {
            using var kept = new MemoryStream();
            var buffer = new byte[8192];
            for (int n; (n = stderr.Read(buffer)) > 0;)
                if (kept.Length < MaxStderrBytes) kept.Write(buffer, 0, (int)Math.Min(n, MaxStderrBytes - kept.Length));
            return Encoding.UTF8.GetString(kept.ToArray());
        });
        var output = Task.Run(() =>
        {
            using var bytes = new MemoryStream();
            var buffer = new byte[81920];
            for (int n; (n = stdout.Read(buffer)) > 0;)
            {
                bytes.Write(buffer, 0, n);
                if (bytes.Length > MaxArtifactBytes) { kill(); throw new InvalidDataException($"the download is over {MaxArtifactBytes} bytes"); }
            }
            return bytes.ToArray();
        });
        // The child's exit is inside the bound too: gh can close both streams and still not exit.
        var exited = Task.WhenAll(output, error).ContinueWith(_ => output.IsCompletedSuccessfully ? exit() : 0, TaskScheduler.Default);
        if (!exited.ContinueWith(_ => { }, TaskScheduler.Default).Wait(timeout))
        {
            kill();
            throw new TimeoutException($"gh api {path} ran past {(int)timeout.TotalSeconds} s and was stopped");
        }
        var zip = output.GetAwaiter().GetResult();
        var code = exited.GetAwaiter().GetResult();
        var message = error.IsCompletedSuccessfully ? error.Result.Trim() : "";
        if (code != 0) throw new InvalidOperationException($"gh api {path} failed ({code}): {(message.Length > 200 ? message[..200] + "..." : message)}");
        return zip;
    }

    /// <summary>Untrusted text on one console line: no control characters, so no line can start a workflow command, no "::", no "##[" or "##vso[".</summary>
    internal static string Plain(string text)
    {
        var line = LegacyCommandPattern().Replace(ControlPattern().Replace(text, " ").Replace("::", ": :", StringComparison.Ordinal), "# #");
        return line.Length > 300 ? line[..300] + "..." : line;
    }

    /// <summary>Untrusted text in a markdown table cell: HTML-encoded, with no pipe, backtick, link bracket, backslash or @-mention.</summary>
    internal static string Cell(string text) => WebUtility.HtmlEncode(Plain(text)).Replace("\\", "&#92;", StringComparison.Ordinal)
        .Replace("|", "&#124;", StringComparison.Ordinal).Replace("`", "&#96;", StringComparison.Ordinal).Replace("@", "&#64;", StringComparison.Ordinal)
        .Replace("[", "&#91;", StringComparison.Ordinal).Replace("]", "&#93;", StringComparison.Ordinal);

    [GeneratedRegex(@"[\p{Cc}\p{Zl}\p{Zp}]+")] private static partial Regex ControlPattern();
    // The runner matches ##[command] and ##vso[command] anywhere in a line.
    [GeneratedRegex(@"##(?=(?:vso)?\[)", RegexOptions.IgnoreCase)] private static partial Regex LegacyCommandPattern();
}
