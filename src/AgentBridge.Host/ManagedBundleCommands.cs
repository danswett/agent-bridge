using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Host.Migration;

namespace AgentBridge.Host;

internal static class ManagedBundleCommands
{
    // A person at this machine's own terminal: on Windows a scheduled task or a service (no interactive session) is nobody (#6112 Hp1J-).
    public static CallerGuard Guard(Func<IReadOnlyList<AgentBridge.Local.KnownProcess>> known, Func<string?> processPath) =>
        new(known, null, hostImage: processPath(),
            sessionOf: OperatingSystem.IsWindows() ? CallerGuard.SessionOf : null, scheduler: CallerGuard.SchedulerProcess);

    sealed record Manifest(string Repository, string Commit, string InstallPath);
    sealed record Version(string Repository, string Commit, string Slot);
    sealed record Selection(Version Current, Version? Previous);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
    };

    internal static async Task<int> RunAsync(IReadOnlyList<string> args, Func<Caller> caller, bool credential,
        TextWriter output, TextWriter error, Func<string, string, string, CancellationToken, Task>? prepare = null,
        CancellationToken ct = default)
    {
        if (args is not ["bundles", "pin" or "show", _])
        { error.WriteLine("usage: bundles pin <manifest.json> | bundles show <install-path>"); return 2; }
        var pin = args[1] == "pin";
        if (pin && (credential || caller().Kind != CallerKind.HostCli))
        { error.WriteLine("{\"state\":\"refused\"}"); return 4; }
        try
        {
            var manifest = pin ? Read<Manifest>(args[2], out _) : null;
            if (manifest is not null) { Validate(manifest.Repository, manifest.Commit); }
            var root = pin ? manifest!.InstallPath : args[2];
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            { throw new ArgumentException("The install path must be absolute."); }
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            Plain(root);
            if (!pin)
            {
                var readLock = Path.Combine(root, ".bundle-lock");
                Plain(readLock);
                using var reading = new FileStream(readLock, FileMode.Open, FileAccess.Read, FileShare.Read);
                Describe(root, Load(root, out _) ?? throw new IOException("No bundle is installed."), output);
                return 0;
            }

            var marker = Path.Combine(root, "bundle-format");
            Plain(marker);
            if (!File.Exists(marker) && Directory.Exists(root)
                && Directory.EnumerateFileSystemEntries(root).Any(p => Path.GetFileName(p) != ".bundle-lock"))
            { throw new IOException("The install path contains unowned content; it was not adopted."); }
            Directory.CreateDirectory(root);
            Plain(root);
            var lockPath = Path.Combine(root, ".bundle-lock");
            Plain(lockPath);
            using var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (!File.Exists(marker))
            {
                if (Directory.EnumerateFileSystemEntries(root).Any(p => p != lockPath))
                { throw new IOException("The install path contains unowned content; it was not adopted."); }
                DurableFile.Replace(marker, "1\n"u8.ToArray(), null);
            }
            if (new FileInfo(marker).Length != 2 || File.ReadAllText(marker) != "1\n") { throw new IOException("Unsupported bundle format."); }
            var previous = Load(root, out var expected);
            if (previous?.Current is { } current && current.Repository == manifest!.Repository && current.Commit == manifest.Commit)
            { Describe(root, previous, output); return 0; }
            var next = new Version(manifest!.Repository, manifest.Commit, Guid.NewGuid().ToString("N"));
            var path = At(root, next);
            Plain(path);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(2));
            await (prepare ?? ((r, c, p, token) => Prepare(r, c, p, token)))(next.Repository, next.Commit, path, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            Plain(path);
            if (!Directory.Exists(path)) { throw new IOException("Preparation did not produce a content directory."); }
            var selection = new Selection(next, previous?.Current);
            var statePath = Path.Combine(root, "current.json");
            Plain(statePath);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(selection, Json);
            if (bytes.Length > 65536) { throw new InvalidDataException("Bundle metadata is too large."); }
            // Both directory identities change in one durable rename; no live directory is renamed or removed.
            DurableFile.Replace(statePath, bytes, expected);
            Describe(root, selection, output);
            return 0;
        }
        catch (Exception e) when (e is ArgumentException or JsonException)
        { error.WriteLine($"invalid bundle: {e.Message}"); return 2; }
        catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException
            or UnauthorizedAccessException or System.ComponentModel.Win32Exception or OperationCanceledException)
        { error.WriteLine($"bundle operation failed: {e.Message}"); return 1; }
    }

    static T Read<T>(string path, out byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[65537];
        var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        if (read > 65536) { throw new InvalidDataException("Bundle metadata is too large."); }
        bytes = buffer.AsSpan(0, read).ToArray();
        return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new JsonException("Missing bundle metadata.");
    }

    static Selection? Load(string root, out string? hash)
    {
        hash = null;
        var path = Path.Combine(root, "current.json");
        Plain(path);
        if (!File.Exists(path)) { return null; }
        var selection = Read<Selection>(path, out var bytes);
        hash = MigrationRecord.Hash(bytes);
        foreach (var version in new[] { selection.Current, selection.Previous })
        {
            if (version is null) { continue; }
            Validate(version.Repository, version.Commit);
            if (!Guid.TryParseExact(version.Slot, "N", out _)) { throw new InvalidDataException("Invalid bundle slot."); }
            Plain(At(root, version));
            if (!Directory.Exists(At(root, version))) { throw new IOException("A selected content directory is missing."); }
        }
        if (selection.Current is null) { throw new InvalidDataException("Missing current bundle."); }
        return selection;
    }

    static string At(string root, Version version) => Path.Combine(root, "versions", $"{version.Commit}-{version.Slot}");

    static void Describe(string root, Selection selection, TextWriter output)
    {
        object? Item(Version? v) => v is null ? null : new { v.Repository, v.Commit, path = At(root, v) };
        output.WriteLine(JsonSerializer.Serialize(new { current = Item(selection.Current), previous = Item(selection.Previous) }, Json));
    }

    static void Validate(string repository, string commit)
    {
        if (repository is null || repository.Any(char.IsControl) || !Uri.TryCreate(repository, UriKind.Absolute, out var uri)
            || uri.Scheme != "https" || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || commit is null || commit.Length != 40 || commit.Any(c => !char.IsAsciiHexDigitLower(c)))
        { throw new ArgumentException("A credential-free HTTPS repository and a lowercase 40-hex commit are required."); }
    }

    static void Plain(string path)
    {
        for (var item = path; item is not null; item = Path.GetDirectoryName(item))
        {
            try
            {
                if ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0)
                { throw new IOException("Bundle paths must not traverse links."); }
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        }
    }

    internal static async Task Prepare(string repository, string commit, string path, CancellationToken ct,
        Func<string, CancellationToken, string[], Task<string>>? run = null)
    {
        run ??= Git;
        Directory.CreateDirectory(path);
        await run(path, ct, ["init", "--quiet", "--template="]);
        await run(path, ct, ["fetch", "--quiet", "--depth=1", "--no-tags", "--no-recurse-submodules", repository, commit]);
        if ((await run(path, ct, ["rev-parse", "--verify", "FETCH_HEAD^{commit}"])).Trim() != commit)
        { throw new InvalidDataException("Fetched content does not match the approved commit."); }
        var modes = await run(path, ct, ["ls-tree", "-r", "--format=%(objectmode)", commit]);
        if (modes.Split('\n', StringSplitOptions.RemoveEmptyEntries).Any(m => m.Trim() is not ("100644" or "100755")))
        { throw new InvalidDataException("Bundle content must not contain links or submodules."); }
        await run(path, ct, ["checkout", "--quiet", "--detach", commit]);
    }

    internal static ProcessStartInfo StartInfo(string path, IReadOnlyDictionary<string, string>? inherited, params string[] args)
    {
        var info = new ProcessStartInfo("git")
        { WorkingDirectory = path, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        if (inherited is not null)
        {
            info.Environment.Clear();
            foreach (var (key, value) in inherited) { info.Environment[key] = value; }
        }
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
        { info.Environment.Remove(key); }
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["GIT_ASKPASS"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        foreach (var arg in new[] { "-c", "core.hooksPath=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null"),
            "-c", "protocol.allow=never", "-c", "protocol.https.allow=always", "-c", "http.followRedirects=false" }.Concat(args))
        { info.ArgumentList.Add(arg); }
        return info;
    }

    static async Task<string> Git(string path, CancellationToken ct, params string[] args)
    {
        using var process = ProcessLaunch.Start(StartInfo(path, null, args)) ?? throw new IOException("Bundle git did not start.");
        try
        {
            var output = Bounded(process.StandardOutput, ct);
            await Drain(output, Bounded(process.StandardError, ct), process.WaitForExitAsync(ct)).WaitAsync(ct);
            if (process.ExitCode != 0) { throw new IOException($"Bundle git failed (exit {process.ExitCode}); the pin was not changed."); }
            return await output;
        }
        catch
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); }
            throw;
        }
    }

    internal static async Task Drain(params Task[] tasks)
    {
        await foreach (var task in Task.WhenEach(tasks)) { await task; }
    }

    static async Task<string> Bounded(StreamReader reader, CancellationToken ct)
    {
        var result = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer, ct)) != 0)
        {
            if (result.Length + read > 1024 * 1024) { throw new InvalidDataException("Bundle git output exceeded its bound."); }
            result.Append(buffer, 0, read);
        }
        return result.ToString();
    }
}
