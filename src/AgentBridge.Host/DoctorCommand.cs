using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace AgentBridge.Host;

// #1528 S1 (Chief S54 ruling, Dec 15): `agent-bridge-host doctor [--json]`. Read-only: it reads this machine's scheduled tasks and reports
// every Slipgates, Fleet or agent-bridge task (by name) that can open a console window: an enabled one whose action starts anything but a
// windowless launcher (wscript, pythonw, agent-bridge-hostw, or conhost --headless). Windows Terminal opens a window for a console program
// even when the task says -WindowStyle Hidden, so an allowlist, failing closed: a program it does not know is a finding. It also reports
// the old agent-ha-bridge tasks (AgentBridgeDaemon*, AgentBridgeDevBoxKeepAwake*), enabled or not, as leftovers. Exit 0 clean, 1 on any
// finding, 2 when the tasks cannot be read. It changes nothing.
public static class DoctorCommand
{
    // Xml null: the task's definition could not be read (an owned one is then a finding, never skipped).
    public sealed record ScheduledTaskEntry(string Path, bool Enabled, string? Xml);
    public sealed record Finding(string Kind, string Task, string? Program);

    public const string Visible = "visible";
    public const string Leftover = "leftover";
    public const string Unreadable = "unreadable";

    static readonly string[] Owned = [AgentBridge.Protocol.Product.Name, "Fleet-", "SG-", "AgentBridge"];
    static readonly string[] Leftovers = ["AgentBridgeDaemon", "AgentBridgeDevBoxKeepAwake"];
    static readonly HashSet<string> Windowless = new(StringComparer.OrdinalIgnoreCase) { "wscript.exe", "pythonw.exe", "agent-bridge-hostw.exe" };

    public static int Run(IReadOnlyList<string> args, TextWriter output, TextWriter error, Func<IReadOnlyList<ScheduledTaskEntry>>? read = null)
    {
        var json = false;
        foreach (var arg in args.Skip(1))
        {
            if (arg == "--json" && !json) { json = true; continue; }
            error.WriteLine("usage: agent-bridge-host doctor [--json]");
            return 2;
        }
        if (read is null && !OperatingSystem.IsWindows()) { error.WriteLine("doctor: Windows only"); return 2; }
        IReadOnlyList<ScheduledTaskEntry> tasks;
        try { tasks = read is not null ? read() : ReadScheduledTasks(); }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException or InvalidOperationException or FileNotFoundException)
        {
            error.WriteLine($"doctor: the scheduled tasks could not be read ({e.GetType().Name})");
            return 2;
        }
        var (count, findings) = Check(tasks);
        if (json) { output.WriteLine(Json(count, findings)); }
        else
        {
            foreach (var f in findings)
            {
                output.WriteLine(f.Kind switch
                {
                    Visible => $"visible: {f.Task} starts {f.Program}, which can open a console window",
                    Leftover => $"leftover: {f.Task} is an old agent-bridge task; remove it",
                    _ => $"unreadable: {f.Task}'s actions could not be read",
                });
            }
            output.WriteLine(findings.Count == 0 ? $"doctor: clean ({count} {AgentBridge.Protocol.Product.Name} tasks checked)"
                : $"doctor: {findings.Count} finding(s) in {count} {AgentBridge.Protocol.Product.Name} tasks checked");
        }
        return findings.Count == 0 ? 0 : 1;
    }

    // The owned tasks among those read, and what is wrong with them.
    internal static (int Checked, List<Finding> Findings) Check(IEnumerable<ScheduledTaskEntry> tasks)
    {
        var findings = new List<Finding>();
        var count = 0;
        foreach (var task in tasks)
        {
            var name = task.Path[(task.Path.LastIndexOf('\\') + 1)..];
            if (!Owned.Any(o => name.StartsWith(o, StringComparison.OrdinalIgnoreCase))) { continue; }
            count++;
            if (Leftovers.Any(l => name.StartsWith(l, StringComparison.OrdinalIgnoreCase))) { findings.Add(new(Leftover, task.Path, null)); continue; }
            if (task.Xml is null) { findings.Add(new(Unreadable, task.Path, null)); continue; }
            if (!task.Enabled) { continue; }
            if (Actions(task.Xml) is not { } actions) { findings.Add(new(Unreadable, task.Path, null)); continue; }
            foreach (var (command, arguments) in actions)
            {
                var program = Program(command);
                if (!Windowless.Contains(program) && !(program.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase) && HasHeadless(arguments)))
                { findings.Add(new(Visible, task.Path, program)); }
            }
        }
        return (count, findings);
    }

    // The task's program actions (Exec), or null when its definition cannot be read. A COM handler action starts no program.
    static List<(string Command, string Arguments)>? Actions(string xml)
    {
        try
        {
            var root = XDocument.Parse(xml).Root;
            if (root is null) { return null; }
            var ns = root.Name.Namespace;
            return [.. root.Descendants(ns + "Exec").Select(e => ((string?)e.Element(ns + "Command") ?? "", (string?)e.Element(ns + "Arguments") ?? ""))];
        }
        catch (XmlException) { return null; }
    }

    // The program's file name, without its quotes or folder; a bare name is taken as an .exe, as Windows runs it.
    static string Program(string command)
    {
        // A task's command is a Windows path on any OS this reads it on: split on either separator, not Path's own.
        var path = command.Trim().Trim('"').Trim();
        var file = path[(path.LastIndexOfAny(['\\', '/']) + 1)..];
        return file.Length == 0 ? "(none)" : Path.HasExtension(file) ? file : file + ".exe";
    }

    // conhost's own options come before the program it starts: --headless counts only among them, never in that program's arguments. An
    // option that takes a value ends the scan (its value is not an option), so such a conhost is a finding: failing closed.
    static bool HasHeadless(string arguments)
    {
        foreach (var token in arguments.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Equals("--headless", StringComparison.OrdinalIgnoreCase)) { return true; }
            if (!token.StartsWith('-')) { return false; }
        }
        return false;
    }

    static string Json(int count, List<Finding> findings)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("checked", count);
            w.WriteStartArray("findings");
            foreach (var f in findings)
            {
                w.WriteStartObject();
                w.WriteString("kind", f.Kind);
                w.WriteString("task", f.Task);
                if (f.Program is { } program) { w.WriteString("program", program); } else { w.WriteNull("program"); }
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    // Every task this user can see, in every folder but Windows' own (\Microsoft), hidden ones too.
    [SupportedOSPlatform("windows")]
    static List<ScheduledTaskEntry> ReadScheduledTasks()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("Task Scheduler is not available");
        var service = Activator.CreateInstance(type)!;
        try
        {
            Call(service, "Connect");
            var found = new List<ScheduledTaskEntry>();
            Walk(Call(service, "GetFolder", @"\")!, found);
            return found;
        }
        finally { Release(service); }
    }

    [SupportedOSPlatform("windows")]
    static void Walk(object folder, List<ScheduledTaskEntry> found)
    {
        const int IncludeHidden = 1;
        try
        {
            var tasks = Call(folder, "GetTasks", IncludeHidden)!;
            try
            {
                foreach (var task in (System.Collections.IEnumerable)tasks)
                {
                    try { found.Add(Entry(task)); }
                    finally { Release(task); }
                }
            }
            finally { Release(tasks); }
            var folders = Call(folder, "GetFolders", 0)!;
            try
            {
                foreach (var child in (System.Collections.IEnumerable)folders)
                {
                    // Owned here until Walk takes it (and releases it): a Path that cannot be read releases it before the failure goes on.
                    bool windows;
                    try { windows = string.Equals((string?)Get(child, "Path"), @"\Microsoft", StringComparison.OrdinalIgnoreCase); }
                    catch { Release(child); throw; }
                    if (windows) { Release(child); continue; }
                    Walk(child, found);
                }
            }
            finally { Release(folders); }
        }
        finally { Release(folder); }
    }

    // One task's path, whether it is enabled and its definition. A definition (or the enabled flag) that cannot be read is kept as unreadable,
    // taken as enabled: it never aborts the scan nor passes as clean. A task whose path cannot be read cannot be told apart and is left out.
    static ScheduledTaskEntry Entry(object task)
    {
        var path = (string?)Get(task, "Path") ?? "";
        try { return new(path, Convert.ToBoolean(Get(task, "Enabled"), System.Globalization.CultureInfo.InvariantCulture), (string?)Get(task, "Xml") ?? ""); }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException or InvalidCastException or FormatException) { return new(path, true, null); }
    }

    static object? Get(object target, string name) => Invoke(target, name, System.Reflection.BindingFlags.GetProperty, []);

    static object? Call(object target, string name, params object?[] args) => Invoke(target, name, System.Reflection.BindingFlags.InvokeMethod, args);

    // Late binding wraps a COM failure in TargetInvocationException; callers see the real one.
    static object? Invoke(object target, string name, System.Reflection.BindingFlags flags, object?[] args)
    {
        try { return target.GetType().InvokeMember(name, flags, null, target, args, System.Globalization.CultureInfo.InvariantCulture); }
        catch (System.Reflection.TargetInvocationException e) when (e.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerException);
            throw;
        }
    }

    static void Release(object? com)
    {
        if (com is not null && OperatingSystem.IsWindows() && Marshal.IsComObject(com)) { Marshal.ReleaseComObject(com); }
    }
}
