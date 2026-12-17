using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgentBridge.Host.Migration;
using Microsoft.Win32.SafeHandles;

namespace AgentBridge.Host;

// The caller holds HostConfigFile.Lock across planning, durable intent, commit and terminal audit.
internal static class LaneDeliveryConfig
{
    const string Parent = "agentMessaging", Leaf = "laneDelivery";
    internal const int MaxBytes = 1024 * 1024;
    static readonly string AbsentRevision = Hash("agent-bridge absent host config v1"u8.ToArray());
    static readonly UTF8Encoding Utf8 = new(false, true);
    internal sealed record Snapshot(string Revision, bool FilePresent, bool ParentPresent, bool? Value);
    internal sealed record Plan(Snapshot Before, string AfterRevision)
    {
        [JsonIgnore] internal byte[]? Contents { get; init; }
    }

    internal static Snapshot Read(string folder) => Load(folder).Snapshot;

    internal static Plan Prepare(string folder, string revision, bool? value,
        bool removeEmptyParent = false, bool removeEmptyFile = false)
    {
        var (before, root, original) = Load(folder);
        if (before.Revision != revision) { throw new DurableFile.ChangedMeanwhileException(HostSettings.FileName); }
        var parent = root[Parent] as JsonObject;
        if (value is { } boolean)
        {
            if (parent is null) { root[Parent] = parent = []; }
            parent[Leaf] = boolean;
        }
        else { parent?.Remove(Leaf); }
        if (removeEmptyParent && parent is { Count: 0 }) { root.Remove(Parent); }
        var absent = root.Count == 0 && (removeEmptyFile || !before.FilePresent);
        byte[]? contents = absent ? null : Utf8.GetBytes(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
        if (before.FilePresent == !absent && before.ParentPresent == root.ContainsKey(Parent) && before.Value == value)
        { contents = original; }
        if (contents?.Length > MaxBytes) { throw new InvalidDataException("config candidate exceeds remote limit"); }
        if (contents is not null) { Validate(Utf8.GetString(contents)); }
        return new(before, contents is null ? AbsentRevision : Hash(contents)) { Contents = contents };
    }

    internal static void Commit(string folder, Plan plan)
    {
        if (Read(folder).Revision != plan.Before.Revision) { throw new DurableFile.ChangedMeanwhileException(HostSettings.FileName); }
        if ((plan.Contents is null ? AbsentRevision : Hash(plan.Contents)) != plan.AfterRevision)
        { throw new InvalidDataException("config plan changed"); }
        if (plan.Before.Revision == plan.AfterRevision) { return; }
        var path = Path.Combine(folder, HostSettings.FileName);
        var expected = plan.Before.FilePresent ? plan.Before.Revision : null;
        if (plan.Contents is { } bytes) { DurableFile.Replace(path, bytes, expected, MatchesPlain); }
        else { DurableFile.Remove(path, expected, MatchesPlain); }
        if (Read(folder).Revision != plan.AfterRevision) { throw new IOException("config commit could not be confirmed"); }
    }

    static bool MatchesPlain(string path, string? revision)
    {
        try { var bytes = ReadBytes(path); return (bytes is null ? null : Hash(bytes)) == revision; }
        // A comparison failure must take DurableFile's restoration/retention path, not its cleanup path.
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) { return false; }
    }

    // For deterministic metadata/open races and comparison failures.
    internal static readonly AsyncLocal<Action<string>?> BeforeOpen = new();

    static byte[]? ReadBytes(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            { throw new InvalidDataException("remote config needs a plain file"); }
            BeforeOpen.Value?.Invoke(path);
            using var handle = OpenPlain(path);
            if ((File.GetAttributes(handle) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            { throw new InvalidDataException("remote config needs a plain file"); }
            using var stream = new FileStream(handle, FileAccess.Read);
            return ReadBytes(stream);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        { return null; }
    }

    static SafeFileHandle OpenPlain(string path)
    {
        SafeFileHandle handle;
        var windows = OperatingSystem.IsWindows();
        var linux = OperatingSystem.IsLinux();
        if (windows)
        {
            const uint genericRead = 0x80000000, openExisting = 3, openReparsePoint = 0x00200000;
            var full = Path.GetFullPath(path);
            if (!full.StartsWith(@"\\?\", StringComparison.Ordinal) && !full.StartsWith(@"\\.\", StringComparison.Ordinal))
            { full = full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full; }
            handle = OpenWindowsFile(full, genericRead, FileShare.Read | FileShare.Delete, 0,
                openExisting, openReparsePoint, 0);
        }
        else if (linux || OperatingSystem.IsMacOS())
        {
            // O_NOFOLLOW rejects a swapped leaf link; O_NONBLOCK also avoids waiting on a swapped FIFO.
            const int linuxCloseOnExec = 0x80000, linuxNonBlock = 0x800;
            // Linux ARM and PowerPC override the generic O_NOFOLLOW value.
            var linuxNoFollow = RuntimeInformation.ProcessArchitecture is
                Architecture.Arm or Architecture.Arm64 or Architecture.Armv6 or Architecture.Ppc64le ? 0x8000 : 0x20000;
            const int macNoFollow = 0x100, macCloseOnExec = 0x1000000, macNonBlock = 4;
            var flags = linux ? linuxNoFollow | linuxCloseOnExec | linuxNonBlock : macNoFollow | macCloseOnExec | macNonBlock;
            handle = new SafeFileHandle((nint)OpenUnixFile(path, flags), ownsHandle: true);
        }
        else { throw new PlatformNotSupportedException("plain config reads are not supported on this platform"); }
        if (!handle.IsInvalid) { return handle; }
        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        if (error == 2) { throw new FileNotFoundException("config disappeared before open", path); }
        if (error == (windows ? 3 : 20)) { throw new DirectoryNotFoundException("config directory disappeared before open"); }
        if (!windows && error == (linux ? 40 : 62)) { throw new InvalidDataException("remote config needs a plain file"); }
        if (windows ? error == 5 : error is 1 or 13)
        { throw new UnauthorizedAccessException("config open was denied", new Win32Exception(error)); }
        throw new IOException("config open failed", new Win32Exception(error));
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle OpenWindowsFile(string path, uint access, FileShare share,
        nint security, uint creation, uint flags, nint template);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    static extern int OpenUnixFile(string path, int flags);

    internal static byte[] ReadBytes(Stream stream)
    {
        var length = stream.Length;
        if (length > MaxBytes) { throw new InvalidDataException("config exceeds remote limit"); }
        var bytes = new byte[(int)length]; stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) { throw new InvalidDataException("config grew past its read bound"); }
        return bytes;
    }

    static (Snapshot Snapshot, JsonObject Root, byte[]? Original) Load(string folder)
    {
        var bytes = ReadBytes(Path.Combine(folder, HostSettings.FileName));
        if (bytes is null) { return (new(AbsentRevision, false, false, null), [], null); }
        var text = Utf8.GetString(bytes);
        if (text.StartsWith('\uFEFF')) { text = text[1..]; }
        Validate(text);
        var root = JsonNode.Parse(text, documentOptions: HostSettings.Options) as JsonObject
            ?? throw new InvalidDataException("config is not an object");
        var parent = root[Parent] as JsonObject;
        if (root.ContainsKey(Parent) && parent is null) { throw new InvalidDataException("agentMessaging is not an object"); }
        bool? value = null;
        if (parent is not null && parent.TryGetPropertyValue(Leaf, out var leaf))
        {
            if (leaf is not JsonValue scalar || !scalar.TryGetValue<bool>(out var boolean))
            { throw new InvalidDataException("laneDelivery is not boolean"); }
            value = boolean;
        }
        return (new(Hash(bytes), true, parent is not null, value), root, bytes);
    }

    static void Validate(string text)
    {
        if (text.StartsWith('\uFEFF')) { text = text[1..]; }
        using var document = JsonDocument.Parse(text, HostSettings.Options);
        if (Duplicates(document.RootElement)) { throw new InvalidDataException("config has duplicate properties"); }
        var (settings, problem) = HostSettings.Parse(text, HostSettings.FileName);
        if (problem is not null || settings.SectionProblems.Any()) { throw new InvalidDataException("config validation failed"); }
    }

    static bool Duplicates(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(g => g.Count() > 1)
            || element.EnumerateObject().Any(p => Duplicates(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().Any(Duplicates),
        _ => false,
    };
    static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
