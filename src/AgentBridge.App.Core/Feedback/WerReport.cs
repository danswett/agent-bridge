using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentBridge.App.Core.Feedback;

// A Windows Error Reporting record (Report.wer, "key=value" lines) of one of Slipgates' own programs, for
// "Include additional diagnostic data" (Eng ruling m21: hang/crash/WER records). Only closed fields leave the
// machine: when, the event type, the program, and the signature fields named below when each is a plain token.
// Paths, loaded modules, command lines, UI text and every other key are never read past this class.
public static partial class WerReport
{
    // The programs Slipgates installs, by the file names WER records them under.
    public static readonly IReadOnlySet<string> OwnPrograms = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "AgentBridge.exe", "agent-bridge-host.exe", "agent-bridge-hostw.exe", "agent-bridge-host-hook.exe", "agent-bridge-injector.exe",
    };

    static readonly IReadOnlySet<string> EventTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "APPCRASH", "AppHangB1", "AppHangXProcB1", "BEX", "BEX64", "CLR20r3", "MoAppCrash", "MoAppHang", "MoAppCrashXProc",
    };

    // Signature fields that describe our process's fault, never the person's files. CLR20r3 names its fields by number.
    static readonly IReadOnlySet<string> SignatureNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Application Version", "Application Timestamp", "Fault Module Name", "Fault Module Version", "Fault Module Timestamp",
        "Exception Code", "Exception Offset", "Hang Signature", "Hang Type",
        "Problem Signature 02", "Problem Signature 03", "Problem Signature 04", "Problem Signature 05",
        "Problem Signature 06", "Problem Signature 07", "Problem Signature 08", "Problem Signature 09",
    };

    // Fields that name a module, assembly or exception type (CLR20r3: 04 is the assembly, 09 the exception type): a third
    // party's or the person's own DLL or type could be private, so only Slipgates' own names and the listed Windows and
    // .NET names pass; anything else, a lookalike prefix included, is masked.
    static readonly IReadOnlySet<string> NamedFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Fault Module Name", "Problem Signature 04", "Problem Signature 09",
    };

    static readonly IReadOnlySet<string> SystemNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "ntdll.dll", "KERNELBASE.dll", "kernel32.dll", "ucrtbase.dll", "msvcrt.dll", "user32.dll", "win32u.dll", "combase.dll",
        "coreclr.dll", "clrjit.dll", "clr.dll", "mscorlib", "mscorlib.dll", "System.Private.CoreLib", "System.Private.CoreLib.dll", "unknown",
        "System.Exception", "System.InvalidOperationException", "System.NullReferenceException", "System.ArgumentException",
        "System.ArgumentNullException", "System.ArgumentOutOfRangeException", "System.IndexOutOfRangeException",
        "System.ObjectDisposedException", "System.OutOfMemoryException", "System.StackOverflowException", "System.AccessViolationException",
        "System.IO.IOException", "System.IO.FileNotFoundException", "System.UnauthorizedAccessException", "System.AggregateException",
        "System.OperationCanceledException", "System.Threading.Tasks.TaskCanceledException", "System.NotSupportedException",
        "System.NotImplementedException", "System.FormatException", "System.InvalidCastException", "System.TimeoutException",
        "System.Collections.Generic.KeyNotFoundException", "System.Runtime.InteropServices.COMException",
        "System.Runtime.InteropServices.SEHException", "System.DivideByZeroException", "System.OverflowException",
        "System.Text.Json.JsonException", "System.ExecutionEngineException", "System.BadImageFormatException", "System.TypeLoadException",
        "System.TypeInitializationException", "System.MissingMethodException", "System.PlatformNotSupportedException",
        "System.ComponentModel.Win32Exception", "System.Net.Http.HttpRequestException", "System.Net.Sockets.SocketException",
    };

    // Slipgates' own assemblies and types.
    static readonly string[] OwnPrefixes = ["AgentBridge.", "agent-bridge"];

    internal static bool KnownName(string value) => SystemNames.Contains(value) || OwnPrograms.Contains(value) || StackHash().IsMatch(value)
        || OwnPrefixes.Any(p => value.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    const int MaxSignatures = 32;

    // The first value of each key; a malformed line is skipped.
    public static IReadOnlyDictionary<string, string> Parse(string text)
    {
        var pairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var eq = line.IndexOf('=');
            if (eq > 0) { pairs.TryAdd(line[..eq], line[(eq + 1)..]); }
        }
        return pairs;
    }

    // The program the report is about: its file name, as WER records it.
    public static string? Program(IReadOnlyDictionary<string, string> pairs) =>
        pairs.TryGetValue("NsAppName", out var name) && name.Length > 0 ? name
        : pairs.TryGetValue("Sig[0].Value", out var sig) && sig.Length > 0 ? sig : null;

    // EventTime is a FILETIME (UTC, 100 ns ticks since 1601).
    public static DateTime? Time(IReadOnlyDictionary<string, string> pairs) =>
        pairs.TryGetValue("EventTime", out var t) && long.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            && ticks is > 0 and <= 2650467743999999999 ? DateTime.FromFileTimeUtc(ticks) : null;

    // The closed fields, one per line: "<UTC time> <event type> <program>", then "  <signature>: <value>".
    public static string Fields(string text)
    {
        var pairs = Parse(text);
        var time = Time(pairs) is { } at ? at.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) : "time unknown";
        var type = pairs.TryGetValue("EventType", out var e) && EventTypes.Contains(e) ? e : "<type masked>";
        var program = Program(pairs) is { } p && OwnPrograms.Contains(p) ? p : "<program masked>";
        var lines = new List<string> { $"{time} {type} {program}" };
        for (var i = 0; i < MaxSignatures; i++)
        {
            if (!pairs.TryGetValue($"Sig[{i}].Name", out var name) || !SignatureNames.Contains(name)) { continue; }
            var value = pairs.TryGetValue($"Sig[{i}].Value", out var v) ? v : "";
            var plain = Plain(value) && (!NamedFields.Contains(name) || KnownName(value));
            lines.Add($"  {name}: {(plain ? value : "<value masked>")}");
        }
        return string.Join('\n', lines);
    }

    // A short token with no sensitive word or secret in it.
    internal static bool Plain(string value) =>
        PlainToken().IsMatch(value) && !FeedbackRedactor.MentionsSensitiveField(value) && !FeedbackRedactor.ContainsSecret(value);

    [GeneratedRegex(@"^StackHash_[0-9a-fA-F]{4}$")]
    private static partial Regex StackHash();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")]
    private static partial Regex PlainToken();
}
