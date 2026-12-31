using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.Quality;

// The update lab's outside probe (#8399): it reads the product from outside, as nothing the
// product reports could, so a downtime is never the product's own claim. Each reading asks three
// things of a real installation: is a host of it running, and from where; does the profile's
// named pipe take a connection and answer hello; does the app show a window that responds.
internal static class UpdateLabProbe
{
    internal const string Usage = """
          update-lab-probe --root DIR --profile-folder DIR --out FILE --stop FILE [--interval-ms 100] [--max-minutes 180]
              The update lab's outside probe: until the --stop file exists, appends one JSON line per
              reading to --out: whether a host of the installation under --root runs, whether the
              profile's pipe answers hello, and whether the app shows a responding window. Windows only.
        """;

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, RespectRequiredConstructorParameters = true };

    // How long the host has to answer one hello before that reading counts it as away.
    const int AnswerWithinMs = 1000;
    const int MaxFrameBytes = 1 << 20;

    internal static Dictionary<string, string> Options(string verb, IReadOnlyList<string> args, string[] required, string[] optional)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i += 2)
        {
            var name = args[i].StartsWith("--", StringComparison.Ordinal) ? args[i][2..] : "";
            if (!required.Contains(name) && !optional.Contains(name)) throw new ArgumentException($"Unexpected argument '{args[i]}'.");
            if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException($"{args[i]} needs a value.");
            options[name] = args[i + 1];
        }
        return required.FirstOrDefault(name => !options.ContainsKey(name)) is { } missing
            ? throw new ArgumentException($"{verb} needs --{missing}.") : options;
    }

    internal static int Number(Dictionary<string, string> options, string name, int otherwise) =>
        !options.TryGetValue(name, out var text) ? otherwise
        : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0 ? value
        : throw new ArgumentException($"--{name} must be a whole number above zero.");

    [QualityCommand("update-lab-probe", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        var options = Options("update-lab-probe", args, ["root", "profile-folder", "out", "stop"], ["interval-ms", "max-minutes"]);
        var (interval, minutes) = (Number(options, "interval-ms", 100), Number(options, "max-minutes", 180));
        if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("update-lab-probe requires Windows.");
        return Run(options["root"], options["profile-folder"], options["out"], options["stop"], interval, minutes);
    }

    // Where a profile's host listens, as the product derives it (AgentBridge.Local's LocalEndpoint):
    // the user's SID and the profile folder, hashed. A product that changes the rule leaves the
    // probe at a pipe nobody serves, which the lab's baseline refuses before anything is offered.
    internal static string PipeName(string userSid, string profileFolder) => "AgentBridge.Host." + Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes($"{userSid}|{Path.GetFullPath(profileFolder).ToLowerInvariant()}")), 0, 8).ToLowerInvariant();

    // One message on the host's pipe (AgentBridge.Local's Frames): a 4-byte little-endian length, then UTF-8 JSON.
    internal static byte[] Frame(ReadOnlySpan<byte> message)
    {
        var frame = new byte[4 + message.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)message.Length);
        message.CopyTo(frame.AsSpan(4));
        return frame;
    }

    internal static byte[] Hello(long id) => JsonSerializer.SerializeToUtf8Bytes(new { id, op = "hello", data = new { } });

    // Null: not the answer to request id (an event, or another request's answer). Otherwise whether
    // the host answered ok, and the version it says it is when it says one.
    internal static bool? Answer(ReadOnlySpan<byte> message, long id, out string? version)
    {
        version = null;
        var reader = new Utf8JsonReader(message);
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("re", out var re) || re.ValueKind != JsonValueKind.Number || !re.TryGetInt64(out var reId) || reId != id) return null;
        if (!root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True) return false;
        if (root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("machine", out var machine) && machine.ValueKind == JsonValueKind.Object
            && machine.TryGetProperty("hostVersion", out var host) && host.ValueKind == JsonValueKind.String) version = host.GetString();
        return true;
    }

    // An image as the readings name it: its place inside the installation, never the user's folders.
    internal static string Relative(string root, string image) => Path.GetRelativePath(root, image).Replace('\\', '/');

    internal static string Line(UpdateLabSample sample) => JsonSerializer.Serialize(sample, Json);

    // The readings of a file the probe wrote. Its last line may be torn (the probe was ended as
    // it wrote); any other line that is not a reading means the file is not the probe's.
    internal static IReadOnlyList<UpdateLabSample> ReadSamples(IEnumerable<string> lines)
    {
        var all = lines.Where(line => line.Length > 0).ToArray();
        List<UpdateLabSample> samples = [];
        for (var i = 0; i < all.Length; i++)
        {
            try { samples.Add(JsonSerializer.Deserialize<UpdateLabSample>(all[i], Json) ?? throw new JsonException()); }
            catch (JsonException) when (i == all.Length - 1) { }
            catch (JsonException) { throw new InvalidDataException($"line {i + 1} of the probe's readings is not a reading"); }
        }
        return samples;
    }

    // The readings file opened to append. A probe ended as it wrote leaves a torn last line; it is cut
    // back to the last whole line first, so the next reading does not land after it mid-file.
    internal static FileStream OpenReadings(string path)
    {
        var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        var end = stream.Length;
        var buffer = new byte[4096];
        while (end > 0)
        {
            var count = (int)Math.Min(buffer.Length, end);
            stream.Position = end - count;
            stream.ReadExactly(buffer, 0, count);
            var newline = Array.LastIndexOf(buffer, (byte)'\n', count - 1, count);
            if (newline >= 0) { end = end - count + newline + 1; break; }
            end -= count;
        }
        stream.SetLength(end);
        stream.Position = end;
        return stream;
    }

    [SupportedOSPlatform("windows")]
    static int Run(string root, string profileFolder, string outFile, string stopFile, int intervalMs, int maxMinutes)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        string sid;
        using (var identity = WindowsIdentity.GetCurrent()) sid = identity.User?.Value ?? throw new InvalidOperationException("this process has no user");
        using var writer = new StreamWriter(OpenReadings(outFile)) { AutoFlush = true };
        using var pipe = new HostPipe(PipeName(sid, profileFolder));
        var clock = Stopwatch.StartNew();
        while (!File.Exists(stopFile) && clock.Elapsed.TotalMinutes < maxMinutes)
        {
            // The pipe's answer can take a second, so the processes and window are read after it and the
            // reading is stamped once all three are in; the next one is scheduled from this one's start.
            var started = clock.ElapsedMilliseconds;
            var answered = pipe.Ask(out var version, out var server);
            List<int> ids = [];
            var images = Images("agent-bridge-host", root, ids);
            var image = ServingHost(server, ids.Zip(images));
            var window = Window(root);
            var (t, utc) = (clock.ElapsedMilliseconds, DateTimeOffset.UtcNow);
            writer.WriteLine(Line(new(t, utc, images.Count > 0, answered, window, image is null ? null : Relative(root, image), version)));
            var wait = started + intervalMs - clock.ElapsedMilliseconds;
            if (wait > 0) Thread.Sleep((int)wait);
        }
        return 0;
    }

    // Keepers, consoles and CLI clients run the same image, so the host is named only by the process
    // that answered the pipe; when nothing answered, no image is the host's.
    public static string? ServingHost(int? server, IEnumerable<(int Id, string Image)> running) =>
        server is { } id ? running.Where(p => p.Id == id).Select(p => p.Image).FirstOrDefault() : null;

    // The images of the running processes of that name that belong to the installation.
    static List<string> Images(string name, string root, List<int>? ids = null)
    {
        List<string> images = [];
        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process)
            {
                try
                {
                    if (process.MainModule?.FileName is not { } file || !file.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                    images.Add(file);
                    ids?.Add(process.Id);
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception) { } // It ended as it was read.
            }
        }
        return images;
    }

    // A visible top-level window of the installation's app that Windows does not count as hung.
    static bool Window(string root)
    {
        List<int> apps = [];
        Images("AgentBridge", root, apps);
        var found = false;
        if (apps.Count > 0)
            EnumWindows((window, _) =>
            {
                GetWindowThreadProcessId(window, out var pid);
                found = apps.Contains((int)pid) && IsWindowVisible(window) && !IsHungAppWindow(window);
                return !found;
            }, IntPtr.Zero);
        return found;
    }

    delegate bool EnumProc(IntPtr window, IntPtr param);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc callback, IntPtr param);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] static extern bool IsHungAppWindow(IntPtr window);

    // One connection kept open and asked hello at every reading, so the probe is one quiet client
    // rather than ten new ones a second; made again whenever it ends, which is how a host that
    // went away and came back is seen. Its end of a pipe whose host has gone does not keep the
    // next host from claiming the name (UpdateLabProbeTests holds Windows to that).
    sealed class HostPipe(string name) : IDisposable
    {
        NamedPipeClientStream? stream;
        long id;

        int? server;

        public bool Ask(out string? version, out int? serverId)
        {
            (version, serverId) = (null, null);
            try
            {
                if (stream is null)
                {
                    // CurrentUserOnly, as the app connects: another user's pipe of this name is never talked to.
                    stream = new(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    stream.Connect(0);
                    server = GetNamedPipeServerProcessId(stream.SafePipeHandle, out var pid) ? (int)pid : null;
                }
                using var limit = new CancellationTokenSource(AnswerWithinMs);
                var request = ++id;
                stream.WriteAsync(Frame(Hello(request)), limit.Token).AsTask().GetAwaiter().GetResult();
                while (Read(4, limit.Token) is { } header && BinaryPrimitives.ReadUInt32LittleEndian(header) is <= MaxFrameBytes and var length
                    && Read((int)length, limit.Token) is { } body)
                    if (Answer(body, request, out version) is { } ok) { if (ok) { serverId = server; return true; } break; }
            }
            catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException or OperationCanceledException or JsonException or ObjectDisposedException) { }
            Dispose();
            return false;
        }

        byte[]? Read(int count, CancellationToken limit)
        {
            var buffer = new byte[count];
            for (var at = 0; at < count;)
            {
                var read = stream!.ReadAsync(buffer.AsMemory(at), limit).AsTask().GetAwaiter().GetResult();
                if (read == 0) return null;
                at += read;
            }
            return buffer;
        }

        public void Dispose() { stream?.Dispose(); (stream, server) = (null, null); }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint serverProcessId);
    }
}