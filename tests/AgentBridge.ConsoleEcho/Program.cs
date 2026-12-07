using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

// agent-bridge-console-echo <log> [--exit-on <line>] [--show <file>] [--line-done <event>]
// agent-bridge-console-echo --args <file> [<argument>...]
//
// Writes "ready <pid> <console window>" to <log>, then one line per key event read from
// its own console input: "key <down> <vk> <char code>". Runs until its console closes or
// it is stopped, or, with --exit-on, until that line is typed and Enter pressed, as an agent
// CLI exits on /exit. With --show, it first writes that file's text to its console, the way
// an agent CLI draws a prompt. Every line is flushed as it is written, so a test reads them
// live. With --line-done, it signals the named event after logging Enter's key-up.
//
// With --args, it writes the arguments it was given after the file, as a JSON array, and
// exits: a stand-in for an agent CLI being launched, so a test sees exactly what it received.
internal static unsafe partial class Program
{
    static int Main(string[] args)
    {
        if (args is ["--parent-pid", var parentFile])
        {
            var status = NtQueryInformationProcess(-1, 0, out var info, (uint)Marshal.SizeOf<ProcessBasicInformation>(), out _);
            if (status < 0) { return 1; }
            File.WriteAllText(parentFile, checked((int)info.Parent).ToString(CultureInfo.InvariantCulture));
            return 0;
        }
        if (args is ["--probe-child", var pidFile, var closeOutput])
        {
            if (closeOutput == "close")
            {
                var output = GetStdHandle(-11);
                var error = GetStdHandle(-12);
                CloseHandle(output);
                if (error != output) { CloseHandle(error); }
            }
            File.WriteAllText(pidFile + ".tmp", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            File.Move(pidFile + ".tmp", pidFile);
            // Outlives every wait in the tests that start it (they end it themselves), so that it
            // can only have gone because what they test ended it, never because time ran out.
            Thread.Sleep(TimeSpan.FromMinutes(5));
            return 0;
        }
        if (args.Length >= 2 && args[0] == "--args")
        {
            File.WriteAllText(args[1], System.Text.Json.JsonSerializer.Serialize(args[2..]), new UTF8Encoding(false));
            return 0;
        }
        if (args.Length is not (1 or 3 or 5 or 7)) { return 2; }
        string? exitOn = null, show = null, lineDoneName = null;
        for (var i = 1; i < args.Length; i += 2)
        {
            switch (args[i])
            {
                case "--exit-on": exitOn = args[i + 1]; break;
                case "--show": show = args[i + 1]; break;
                case "--line-done": lineDoneName = args[i + 1]; break;
                default: return 2;
            }
        }
        if (lineDoneName is not null && !OperatingSystem.IsWindows()) { return 2; }
        using var lineDone = lineDoneName is not null && OperatingSystem.IsWindows()
            ? EventWaitHandle.OpenExisting(lineDoneName) : null;
        var line = new StringBuilder();
        using var log = new FileStream(args[0], FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        void Say(string line)
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            log.Write(bytes);
            log.Flush();
        }

        if (show is not null)
        {
            var text = File.ReadAllText(show).Replace("\r\n", "\n").Replace("\n", "\r\n");
            fixed (char* first = text)
            {
                if (!WriteConsoleW(GetStdHandle(-11), first, (uint)text.Length, out _, 0)) { return 1; }
            }
        }

        var input = GetStdHandle(-10);
        Say(string.Create(CultureInfo.InvariantCulture, $"ready {Environment.ProcessId} {GetConsoleWindow()}"));
        var records = new InputRecord[64];
        while (true)
        {
            uint read;
            fixed (InputRecord* first = records)
            {
                if (!ReadConsoleInputW(input, first, (uint)records.Length, out read)) { return 1; }
            }
            for (var i = 0; i < read; i++)
            {
                var r = records[i];
                if (r.EventType != 1) { continue; }
                Say(string.Create(CultureInfo.InvariantCulture, $"key {r.KeyDown} {r.VirtualKeyCode} {(int)r.UnicodeChar}"));
                if (r.KeyDown == 0 && r.VirtualKeyCode == 13 && r.UnicodeChar == '\r') { lineDone?.Set(); }
                if (r.KeyDown == 0 || exitOn is null) { continue; }
                if (r.UnicodeChar != '\r') { line.Append(r.UnicodeChar); continue; }
                if (line.ToString() == exitOn) { Say("exiting"); return 0; }
                line.Clear();
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessBasicInformation
    {
        public nint ExitStatus, Peb, Affinity, Priority, Id, Parent;
    }

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryInformationProcess(nint process, int informationClass, out ProcessBasicInformation info, uint size, out uint returned);

    [StructLayout(LayoutKind.Explicit, Size = 20)]
    struct InputRecord
    {
        [FieldOffset(0)] public ushort EventType;
        [FieldOffset(4)] public int KeyDown;
        [FieldOffset(8)] public ushort RepeatCount;
        [FieldOffset(10)] public ushort VirtualKeyCode;
        [FieldOffset(12)] public ushort VirtualScanCode;
        [FieldOffset(14)] public char UnicodeChar;
        [FieldOffset(16)] public uint ControlKeyState;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GetStdHandle(int which);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetConsoleWindow();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WriteConsoleW(nint output, char* text, uint length, out uint written, nint reserved);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReadConsoleInputW(nint input, InputRecord* records, uint length, out uint read);
}
