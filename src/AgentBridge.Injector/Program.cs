using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Windows;

namespace AgentBridge.Injector;

// agent-bridge-injector <pid> [--screen | --widen <columns> <created> | --launch-size <columns> <created> | --identity <created>]
//
// Reads a key plan on stdin (KeyPlan.ToWorkerScript in AgentBridge.Host.Delivery) and
// types it into the console of <pid>, one attach-write-detach per send, the shape
// agent-ha-bridge's ConsoleInjector.Send has long delivered with. It reports on stdout,
// one line each, flushed:
//
//   writing <n>[ enter|queue|tab] before every write, so whoever started it knows
//                         a key may have landed whatever happens next
//   wrote <n>             send n is complete
//   ok                    every send is complete
//   fail <stage> <code>   it stopped: usage, plan, attach, input, final, write or partial, with
//                         the Win32 error
//
// An attach refused with error 1 is tried again for a short while first (ConsoleAttachRetry,
// #6168). One that needed it says "note attach retried <n> <ms>" on stderr, in every mode: not
// stdout, where a host from before it reads an identity as exactly two lines; a host has always
// read stderr to its end, and one from before this drops it.
//
// A plan whose second line is "final" ends at an "end" line, and stdin stays open: for each
// send, once attached with the console input open and before reading the screen, it says
// "ready <n>" and types only if the next stdin line is "go"; anything else, or none, is
// "fail final 0" with nothing of that send written.
//
// A send may name rows of the console's visible window and their text: it is typed only if,
// inside the same attach, every one still reads so; otherwise "fail screen 0" and nothing of
// it is written. It may also check what rows say, in the same read (KeyPlan's ScreenRowCheck):
// "~<row>" shows none of the given parts (split at '·' and at runs of two or more spaces,
// trimmed), "+<row>" contains one of the given texts, "-<row>" contains none of them, "_<row>"
// is blank (ASCII spaces at most) and so is every row below it, "^<row>" starts, leading
// spaces aside, with none of them; "!<row>" contains none ignoring case; "@<row>" has the console's
// cursor on that row of the window, at the column given (the cell an input box's caret is in, which tells an empty box
// showing a hint from the same words typed: Claude Code 2.1.340 and Copilot CLI 1.0.103, seen live). With --screen
// nothing is typed at all: it says "row <base64>" for each row
// of the visible window, top to bottom, then "cursor <column> <row>" when the cursor is inside the window (row counted
// from its top, as the rows are), then "ok". With --widen nothing is typed either: only
// while <pid> is still the process created at <created> (a FILETIME), held open throughout,
// else "fail process <code>", the console's screen buffer is made at least <columns> wide
// (SetConsoleScreenBufferSize, its
// height kept), the width an agent in it draws to, and it says "width <columns>" as read back,
// then "ok". A buffer already as wide is left as it is.
// --launch-size also grows the visible window to that width and at least 30 rows,
// verifies both window and buffer, and fails if the terminal cannot provide them.
//
// The host treats a worker that ends any other way after a "writing" line as "some of the
// answer may have gone", and never retries it. It is a separate process because Windows
// ends every process attached to a console when that console's window closes (spike S1).
internal static unsafe partial class Program
{
    const string Header = SubmitKeys.Protocol;

    static Stream output = Stream.Null;
    static Stream notes = Stream.Null;
    static readonly ConsoleAttachRetry Attaching = new();
    static StreamReader? commands;
    static bool final;

    static int Main(string[] args)
    {
        // Taken before any attach: these are the pipes the host gave us, and stay so.
        output = Console.OpenStandardOutput();
        notes = Console.OpenStandardError();
        var columns = 0;
        long created = 0;
        if (args.Length is not (1 or 2 or 3 or 4) || (args.Length == 2 && args[1] != "--screen")
            || (args.Length == 3 && (args[1] != "--identity" || !long.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out created) || created <= 0))
            || (args.Length == 4 && (args[1] is not ("--widen" or "--launch-size") || !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out columns) || columns is < 1 or > short.MaxValue
                || !long.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out created) || created <= 0))
            || !uint.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid == 0)
        {
            Say("fail usage 0");
            return 2;
        }
        if (args.Length == 2) { return Screen(pid); }
        if (args.Length == 3) { return Identity(pid, created); }
        if (args.Length == 4) { return Widen(pid, (short)columns, created, args[1] == "--launch-size"); }
        var sends = Read(Console.OpenStandardInput());
        if (sends is null)
        {
            Say("fail plan 0");
            return 2;
        }
        Ignore();
        for (var i = 0; i < sends.Count; i++)
        {
            if (Send(pid, i, sends[i]) is { } failure)
            {
                Say(failure);
                return 3;
            }
        }
        Say("ok");
        return 0;
    }

    sealed record KeySend(string Text, SubmitKey Submit, int EnterDelayMs, int PauseAfterMs, List<(int Row, string Text)> Expect, List<(char Kind, int Row, string[] Values)> Checks);
    // The cursor's cell in the visible window, or null when it is outside it.
    readonly record struct Cell(int Column, int Row);

    static List<KeySend>? Read(Stream input)
    {
        // Line by line, not to the end: a plan with a final check ends at "end", and stdin stays open for "go" (#5993).
        commands = new StreamReader(input, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false);
        if (commands.ReadLine() != Header) { return null; }
        final = false;
        var sends = new List<KeySend>();
        for (var first = true; ; first = false)
        {
            var line = commands.ReadLine();
            if (line is null) { return final ? null : sends; }
            if (final && line == "end") { return sends; }
            if (first && line == "final") { final = true; continue; }
            if (line.Length == 0) { continue; }
            var parts = line.Split(' ');
            if (parts.Length < 5 || (parts.Length - 5) % 2 != 0 || parts[0] != "send"
                || !SubmitKeys.TryDecode(parts[2], out var submit)) { return null; }
            try
            {
                var text = Encoding.UTF8.GetString(Convert.FromBase64String(parts[1]));
                var expect = new List<(int, string)>();
                var checks = new List<(char, int, string[])>();
                for (var k = 5; k < parts.Length; k += 2)
                {
                    var value = Encoding.UTF8.GetString(Convert.FromBase64String(parts[k + 1]));
                    if (parts[k].Length > 0 && parts[k][0] is '~' or '+' or '-' or '_' or '^' or '!' or '@') { checks.Add((parts[k][0], int.Parse(parts[k][1..], NumberStyles.None, CultureInfo.InvariantCulture), value.Split('\n'))); }
                    else { expect.Add((int.Parse(parts[k], NumberStyles.None, CultureInfo.InvariantCulture), value)); }
                }
                sends.Add(new KeySend(text, submit,
                    int.Parse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture),
                    int.Parse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture), expect, checks));
            }
            catch (FormatException) { return null; }
            catch (OverflowException) { return null; }
        }
    }

    static string? Send(uint pid, int index, KeySend send)
    {
        // An attach refused with error 1 is tried again inside Attach, and nowhere later (#6168):
        // before "ready", the screen read and any write, so nothing of this send has gone and no
        // "writing" is said until one attach has succeeded. A retry repeats only the attach,
        // never a key, and the host's final check and the screen checks still follow it.
        if (Attach(pid) is { } refused) { return $"fail attach {refused}"; }
        // Again after attaching: spike S1 found a registration made before AttachConsole
        // does not cover the console attached later, and a Ctrl+C typed in that window
        // would otherwise end this process mid-answer.
        Ignore();
        var input = CreateFile("CONIN$", GenericRead | GenericWrite, FileShareRead | FileShareWrite, 0, OpenExisting, 0, 0);
        if (input == -1)
        {
            var error = Marshal.GetLastPInvokeError();
            FreeConsole();
            return $"fail input {error}";
        }
        try
        {
            if (final)
            {
                // Attached, the input open: the host re-asks its final check now and answers "go" only if it still holds.
                Say($"ready {index}");
                if (commands?.ReadLine() != "go") { return "fail final 0"; }
            }
            if (send.Expect.Count > 0 || send.Checks.Count > 0)
            {
                var (rows, failure, cursor) = Window();
                if (rows is null) { return failure; }
                foreach (var (row, expected) in send.Expect)
                {
                    if (row >= rows.Count || !string.Equals(rows[row], expected.TrimEnd(' '), StringComparison.Ordinal)) { return "fail screen 0"; }
                }
                foreach (var (kind, row, values) in send.Checks)
                {
                    if (!Passes(rows, kind, row, values, cursor)) { return "fail screen 0"; }
                }
            }
            if (send.Text.Length > 0)
            {
                Say($"writing {index}");
                if (Write(input, send.Text) is { } failed) { return failed; }
            }
            if (send.Submit != SubmitKey.None)
            {
                // A separate keystroke after a pause: a burst of characters is a paste, and
                // an Enter inside it would not submit.
                if (send.EnterDelayMs > 0) { Thread.Sleep(send.EnterDelayMs); }
                Say($"writing {index} {send.Submit.ToString().ToLowerInvariant()}");
                if (Write(input, ConsoleKeyInput.Submit(send.Submit)) is { } failed) { return failed; }
            }
        }
        finally
        {
            CloseHandle(input);
            FreeConsole();
        }
        Say($"wrote {index}");
        if (send.PauseAfterMs > 0) { Thread.Sleep(send.PauseAfterMs); }
        return null;
    }

    static int Identity(uint pid, long created)
    {
        var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process == 0) { Say($"fail process {Marshal.GetLastPInvokeError()}"); return 3; }
        try
        {
            bool Current() => GetExitCodeProcess(process, out var code) && code == StillActive
                && GetProcessTimes(process, out var actual, out _, out _, out _) && actual == created;
            if (!Current()) { Say("fail process 0"); return 3; }
            char* image = stackalloc char[32768];
            uint length = 32768;
            if (!QueryFullProcessImageNameW(process, 0, image, ref length)) { Say($"fail identity {Marshal.GetLastPInvokeError()}"); return 3; }
            var executable = new string(image, 0, (int)length);
            if (Attach(pid) is { } refused) { Say($"fail attach {refused}"); return 3; }
            Ignore();
            try
            {
                var input = CreateFile("CONIN$", GenericRead, FileShareRead | FileShareWrite, 0, OpenExisting, 0, 0);
                if (input == -1) { Say($"fail input {Marshal.GetLastPInvokeError()}"); return 3; }
                try
                {
                    if (!GetConsoleMode(input, out var mode)) { Say($"fail input {Marshal.GetLastPInvokeError()}"); return 3; }
                    var console = (ulong)(nuint)GetConsoleWindow();
                    GetWindowThreadProcessId((nint)(nuint)console, out var consolePid);
                    var consoleProcess = OpenProcess(ProcessQueryLimitedInformation, false, consolePid);
                    if (console == 0 || consoleProcess == 0) { Say("fail identity 0"); return 3; }
                    try
                    {
                        if (!GetProcessTimes(consoleProcess, out var consoleStart, out _, out _, out _)) { Say("fail identity 0"); return 3; }
                        var cli = Fingerprint(executable);
                        var injector = Fingerprint(Environment.ProcessPath ?? throw new InvalidDataException("missing worker image"));
                        GetWindowThreadProcessId((nint)(nuint)console, out var stillOwner);
                        if (!Current() || GetConsoleWindow() != (nint)(nuint)console || stillOwner != consolePid
                            || !GetConsoleMode(input, out var actualMode) || actualMode != mode
                            || !GetExitCodeProcess(consoleProcess, out var code) || code != StillActive) { Say("fail identity 0"); return 3; }
                        Say(string.Create(CultureInfo.InvariantCulture, $"identity {pid} {created} {console}:{consolePid}:{consoleStart} {mode} {cli} {injector} {B64(Header)}"));
                    }
                    finally { CloseHandle(consoleProcess); }
                    Say("ok");
                    return 0;
                }
                finally { CloseHandle(input); }
            }
            finally { FreeConsole(); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { Say("fail identity 0"); return 3; }
        finally { CloseHandle(process); }
    }

    static string B64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    static string Fingerprint(string path)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var version = FileVersionInfo.GetVersionInfo(path).FileVersion;
        if (string.IsNullOrWhiteSpace(version)) { throw new InvalidDataException("missing image version"); }
        return $"{B64(path)} {B64(version)} {Convert.ToHexString(SHA256.HashData(file))}";
    }

    static int Screen(uint pid)
    {
        if (Attach(pid) is { } refused)
        {
            Say($"fail attach {refused}");
            return 3;
        }
        Ignore();
        List<string>? rows;
        string? failure;
        Cell? cursor;
        (uint Page, uint MaxCharSize)? page;
        try { ((rows, failure, cursor), page) = (Window(), CodePage()); }
        finally { FreeConsole(); }
        if (rows is null)
        {
            Say(failure!);
            return 3;
        }
        foreach (var row in rows) { Say("row " + Convert.ToBase64String(Encoding.UTF8.GetBytes(row))); }
        // After the rows, so a host from before it (which reads only "row" and the last line) is unchanged.
        if (cursor is { } at) { Say(string.Create(CultureInfo.InvariantCulture, $"cursor {at.Column} {at.Row}")); }
        // The same way: a host from before reads no code page, and a host without one takes the console for East Asian (#8063).
        if (page is { } cp) { Say(string.Create(CultureInfo.InvariantCulture, $"codepage {cp.Page} {cp.MaxCharSize}")); }
        Say("ok");
        return 0;
    }

    // The attached console's active screen buffer made at least `columns` wide. The console host
    // takes no width from STARTUPINFO (its buffer follows its window, which the screen clamps,
    // while "wrap text output on resize" is on, as it is by default); a buffer set wider than its
    // window afterwards is kept, the window scrolling across it, until the window is restored
    // from minimized or resized, when the buffer follows the window again (#1123).
    static int Widen(uint pid, short columns, long created, bool launchSize)
    {
        // The process must be the one the host started (its creation time, as a FILETIME), and is
        // held open until the widen is done, so its id cannot pass to another process meanwhile.
        var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process == 0)
        {
            Say($"fail process {Marshal.GetLastPInvokeError()}");
            return 3;
        }
        try
        {
            if (!GetExitCodeProcess(process, out var code) || code != StillActive
                || !GetProcessTimes(process, out var actual, out _, out _, out _) || actual != created)
            {
                Say("fail process 0");
                return 3;
            }
            return WidenAttached(pid, columns, launchSize);
        }
        finally { CloseHandle(process); }
    }

    static int WidenAttached(uint pid, short columns, bool launchSize)
    {
        if (Attach(pid) is { } refused)
        {
            Say($"fail attach {refused}");
            return 3;
        }
        Ignore();
        try
        {
            var screen = CreateFile("CONOUT$", GenericRead | GenericWrite, FileShareRead | FileShareWrite, 0, OpenExisting, 0, 0);
            if (screen == -1)
            {
                Say($"fail output {Marshal.GetLastPInvokeError()}");
                return 3;
            }
            try
            {
                if (!GetConsoleScreenBufferInfo(screen, out var info))
                {
                    Say($"fail output {Marshal.GetLastPInvokeError()}");
                    return 3;
                }
                if (launchSize ? !ConsoleLaunchSize.Apply(new NativeConsoleSize(screen), columns)
                    : info.SizeX < columns && !SetConsoleScreenBufferSize(screen, new Coord { X = columns, Y = info.SizeY }))
                {
                    Say($"fail widen {Marshal.GetLastPInvokeError()}");
                    return 3;
                }
                if (!GetConsoleScreenBufferInfo(screen, out info))
                {
                    Say($"fail output {Marshal.GetLastPInvokeError()}");
                    return 3;
                }
                Say(string.Create(CultureInfo.InvariantCulture, $"width {info.SizeX}"));
            }
            finally { CloseHandle(screen); }
        }
        finally { FreeConsole(); }
        Say("ok");
        return 0;
    }

    sealed class NativeConsoleSize(nint screen) : IConsoleSize
    {
        public bool Read(out ConsoleGeometry geometry)
        {
            var read = GetConsoleScreenBufferInfo(screen, out var info);
            geometry = new(info.SizeX, info.SizeY, info.WindowLeft, info.WindowTop, info.WindowRight, info.WindowBottom);
            return read;
        }

        public bool Buffer(short columns, short rows) => SetConsoleScreenBufferSize(screen, new Coord { X = columns, Y = rows });

        public bool Window(short left, short top, short right, short bottom)
        {
            var rectangle = new SmallRect { Left = left, Top = top, Right = right, Bottom = bottom };
            return SetConsoleWindowInfo(screen, true, ref rectangle);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SmallRect { public short Left, Top, Right, Bottom; }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleWindowInfo(nint output, [MarshalAs(UnmanagedType.Bool)] bool absolute, ref SmallRect rectangle);

    // The visible rows of the attached console's active screen buffer, each whole (the
    // buffer's full width, as the agent draws to it: libuv takes a console's columns from its
    // buffer, so a window narrower than its buffer, clamped to the screen or scrolled, still
    // reads as drawn), with trailing spaces removed. Only read: nothing is written to CONOUT$.
    static (List<string>? Rows, string? Failure, Cell? Cursor) Window()
    {
        var screen = CreateFile("CONOUT$", GenericRead | GenericWrite, FileShareRead | FileShareWrite, 0, OpenExisting, 0, 0);
        if (screen == -1) { return (null, $"fail output {Marshal.GetLastPInvokeError()}", null); }
        try
        {
            if (!GetConsoleScreenBufferInfo(screen, out var info)) { return (null, $"fail output {Marshal.GetLastPInvokeError()}", null); }
            var width = Math.Max((int)info.SizeX, info.WindowRight + 1);
            if (width <= 0 || info.WindowBottom < info.WindowTop) { return (null, "fail output 0", null); }
            var buffer = new char[width];
            var rows = new List<string>();
            for (var y = info.WindowTop; y <= info.WindowBottom; y++)
            {
                uint read;
                fixed (char* first = buffer)
                {
                    if (!ReadConsoleOutputCharacterW(screen, first, (uint)width, new Coord { X = 0, Y = (short)y }, out read))
                    {
                        return (null, $"fail output {Marshal.GetLastPInvokeError()}", null);
                    }
                }
                // Only the window's padding, which is ASCII spaces: a no-break or other Unicode
                // space at a row's end is something drawn there, a draft of nothing else among
                // them (#843 review, Copilot 4477100469).
                rows.Add(new string(buffer, 0, (int)read).TrimEnd(' '));
            }
            // From the same buffer read as the rows' window, so the cell is in the rows' own coordinates. Outside the window
            // (scrolled away) it is no cell of what was read.
            Cell? cursor = info.CursorY >= info.WindowTop && info.CursorY <= info.WindowBottom && info.CursorX >= 0
                ? new Cell(info.CursorX, info.CursorY - info.WindowTop) : null;
            return (rows, null, cursor);
        }
        finally { CloseHandle(screen); }
    }

    // Every UTF-16 code unit as its own key down and key up, Unicode throughout: a character
    // outside the BMP is its surrogate pair, two key events. The records go to the API by
    // pointer, never marshalled, so nothing can pass UnicodeChar through a code page
    // (agent-ha-bridge's struct, declared without CharSet, did, and turned "–" and CJK into "?").
    static string? Write(nint input, string text) => Write(input, ConsoleKeyInput.Text(text));

    static string? Write(nint input, ConsoleKeyRecord[] records)
    {
        fixed (ConsoleKeyRecord* first = records)
        {
            if (!WriteConsoleInputW(input, first, (uint)records.Length, out var written)) { return $"fail write {Marshal.GetLastPInvokeError()}"; }
            if (written != records.Length) { return $"fail partial {written}"; }
        }
        return null;
    }

    // Attached to the console of pid, or the Win32 error: the one place the worker attaches.
    // Every attempt frees first: a process holds one console at a time, and AttachConsole fails
    // while it has one. Windows sometimes refuses an attach that follows this process's own
    // detach from the same console at once (error 1), so that alone is tried again, for at most
    // ConsoleAttachRetry.AttachBoundMs; when that runs out the error is the same 1 as before.
    static int? Attach(uint pid)
    {
        var refused = Attaching.Attach(() =>
        {
            FreeConsole();
            return AttachConsole(pid) ? null : Marshal.GetLastPInvokeError();
        }, Thread.Sleep, out var retries);
        if (retries > 0)
        {
            var note = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"note attach retried {retries} {retries * ConsoleAttachRetry.StepMs}\n"));
            try
            {
                notes.Write(note);
                notes.Flush();
            }
            // Nobody is reading; the attach is what matters.
            catch (IOException) { }
        }
        return refused;
    }

    static void Say(string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        try
        {
            output.Write(bytes);
            output.Flush();
        }
        // The host has gone; there is nobody left to tell.
        catch (IOException) { }
    }

    static void Ignore()
    {
        // The "ignore Ctrl+C" attribute, and a handler that says every event was handled.
        SetConsoleCtrlHandler(null, true);
        SetConsoleCtrlHandler(&Handled, false);
        SetConsoleCtrlHandler(&Handled, true);
    }

    [UnmanagedCallersOnly]
    static int Handled(uint type) => 1;

    [StructLayout(LayoutKind.Sequential)]
    struct Coord
    {
        public short X;
        public short Y;
    }

    // CONSOLE_SCREEN_BUFFER_INFO: size, cursor, attributes, window, largest window.
    [StructLayout(LayoutKind.Sequential)]
    struct ScreenBufferInfo
    {
        public short SizeX;
        public short SizeY;
        public short CursorX;
        public short CursorY;
        public ushort Attributes;
        public short WindowLeft;
        public short WindowTop;
        public short WindowRight;
        public short WindowBottom;
        public short MaxX;
        public short MaxY;
    }

    const uint GenericRead = 0x80000000;
    const uint GenericWrite = 0x40000000;
    const uint FileShareRead = 1;
    const uint FileShareWrite = 2;
    const uint OpenExisting = 3;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FreeConsole();

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetConsoleScreenBufferInfo(nint output, out ScreenBufferInfo info);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleScreenBufferSize(nint output, Coord size);

    const uint ProcessQueryLimitedInformation = 0x1000;
    const uint StillActive = 259;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageNameW(nint process, uint flags, char* image, ref uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetConsoleMode(nint input, out uint mode);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetConsoleWindow();

    // The attached console's output code page and the most bytes a character takes in it, or null when either cannot be read.
    static (uint Page, uint MaxCharSize)? CodePage()
    {
        var page = GetConsoleOutputCP();
        return page != 0 && GetCPInfo(page, out var info) && info.MaxCharSize > 0 ? (page, info.MaxCharSize) : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct CodePageInfo { public uint MaxCharSize; public fixed byte DefaultChar[2]; public fixed byte LeadByte[12]; }

    [LibraryImport("kernel32.dll")]
    private static partial uint GetConsoleOutputCP();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCPInfo(uint codePage, out CodePageInfo info);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(nint process, out uint code);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessTimes(nint process, out long creation, out long exit, out long kernel, out long user);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReadConsoleOutputCharacterW(nint output, char* characters, uint length, Coord at, out uint read);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WriteConsoleInputW(nint input, ConsoleKeyRecord* records, uint length, out uint written);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleCtrlHandler(delegate* unmanaged<uint, int> handler, [MarshalAs(UnmanagedType.Bool)] bool add);

    // The same as AgentBridge.Host.Delivery's ScreenRowCheck.Passes, which writes the plan.
    static bool Passes(List<string> rows, char kind, int row, string[] values, Cell? cursor) => kind == '@'
        // Exactly one column, in plain digits: anything else names no cell, and nothing is typed.
        ? cursor is { } at && at.Row == row && values is [var column] && int.TryParse(column, NumberStyles.None, CultureInfo.InvariantCulture, out var wanted) && at.Column == wanted
        : kind == '_'
        ? rows.Skip(row).All(r => r.Trim(' ').Length == 0)
        : row < rows.Count && kind switch
    {
        '~' => !Parts(rows[row]).Any(values.Contains),
        '+' => values.Any(v => rows[row].Contains(v, StringComparison.Ordinal)),
        '-' => !values.Any(v => rows[row].Contains(v, StringComparison.Ordinal)),
        '!' => !values.Any(v => rows[row].Contains(v, StringComparison.OrdinalIgnoreCase)),
        _ => !values.Any(v => rows[row].TrimStart(' ').StartsWith(v, StringComparison.Ordinal)),
    };

    // A row read as a footer is: its parts between '·' and runs of two or more spaces, trimmed.
    // The same as AgentBridge.Host.Delivery's ScreenParts.Of.
    static IEnumerable<string> Parts(string row) =>
        row.Split('\u00B7').SelectMany(part => System.Text.RegularExpressions.Regex.Split(part, " {2,}")).Select(part => part.Trim()).Where(part => part.Length > 0);
}
