using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace AgentBridge.Quality;

// The live check behind the Codex Clear key (SubmitKey.Clear, worker token "4"): what one real Ctrl+E then Ctrl+U takes
// out of a real Codex composer. Runs only on a disposable hosted runner (codex-clear-lab.yml), never beside a bridge.
static class CodexClearLab
{
    internal const string Usage = """
          codex-clear-lab --injector EXE --case codex-clear-wrapped|codex-clear-short [--codex CMD] [--cwd DIR]
              Lab only (codex-clear-lab.yml on a hosted runner): starts Codex in a new 100x30 console, types the
              case's words without submitting, then presses Clear (agent-bridge-keys 4) up to 16 times. Passes
              when the box empties, every read was a start of the words and CODEX_HOME recorded no new user
              turn. Never presses Enter. Refused unless on a GitHub-hosted Windows runner with CODEX_HOME an
              existing directory inside RUNNER_TEMP.
        """;

    internal const string Header = "agent-bridge-keys 4";
    internal const int Rounds = 16;
    static readonly string[] Dialog = ["Press enter to confirm", "esc to cancel", "Would you like to", "enter to submit"];

    internal sealed record Box(IReadOnlyList<string> Lines, bool Empty)
    {
        public string Content => string.Join(' ', Lines);
    }
    internal sealed record Verdict(bool Passed, string Reason, int Presses);

    // Wrapped: one logical line over three or more rows of a 100-column box. Short: one row.
    internal static string Words(string name) => name switch
    {
        "codex-clear-wrapped" => string.Join(' ', Enumerable.Range(1, 38).Select(i => $"lab{i:0000}")).PadRight(300, 'z')[..300],
        "codex-clear-short" => string.Join(' ', Enumerable.Range(1, 5).Select(i => $"lab{i:0000}")).PadRight(40, 'z')[..40],
        _ => throw new ArgumentException(Usage),
    };

    [QualityCommand("codex-clear-lab", Usage, 12)]
    internal static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is not ("--injector" or "--case" or "--codex" or "--cwd") || i + 1 == args.Count || !options.TryAdd(args[i], args[++i]))
                throw new ArgumentException(Usage);
        }
        var injector = options.GetValueOrDefault("--injector");
        if (string.IsNullOrWhiteSpace(injector)) throw new ArgumentException(Usage);
        var name = options.GetValueOrDefault("--case") ?? "";
        var words = Words(name);
        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!Allowed(Environment.GetEnvironmentVariable, OperatingSystem.IsWindows()))
        {
            output.WriteLine("codex-clear-lab: refused: only on a GitHub-hosted Windows runner, with CODEX_HOME an existing directory inside RUNNER_TEMP");
            return 2;
        }
        var cwd = options.GetValueOrDefault("--cwd") ?? Directory.CreateTempSubdirectory("codex-clear-lab-").FullName;
        var codex = options.GetValueOrDefault("--codex") ?? "codex";
        // Shell execute gives Codex a console of its own; it inherits this process's environment (CODEX_HOME, the dummy key).
        using var console = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c \"mode con: cols=100 lines=30 & {codex}\"")
        {
            UseShellExecute = true, WorkingDirectory = cwd,
        }) ?? throw new InvalidOperationException("Codex did not start");
        try
        {
            var verdict = Execute(words, output, (script, screen) => Inject(injector, console.Id, script, screen), Thread.Sleep,
                codexHome, name == "codex-clear-short" ? 1 : Rounds);
            output.WriteLine($"codex-clear-lab {name}: {(verdict.Passed ? "pass" : "FAIL")} {verdict.Reason} presses={verdict.Presses}");
            return verdict.Passed ? 0 : 1;
        }
        finally
        {
            if (!console.HasExited) { console.Kill(entireProcessTree: true); console.WaitForExit(10_000); }
        }
    }

    // Only a disposable GitHub-hosted Windows runner, with a CODEX_HOME of the lab's own inside RUNNER_TEMP, before any
    // directory is made or Codex started.
    internal static bool Allowed(Func<string, string?> env, bool windows)
    {
        var temp = env("RUNNER_TEMP");
        var home = env("CODEX_HOME");
        return windows && env("GITHUB_ACTIONS") == "true" && env("RUNNER_ENVIRONMENT") == "github-hosted"
            && !string.IsNullOrEmpty(temp) && !string.IsNullOrEmpty(home) && Directory.Exists(home)
            && Path.GetFullPath(home).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(temp)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    // The Codex box as the host reads it (CodexComposer): the last row starting with '›', its wrapped rows, and empty while
    // "? for shortcuts" shows below it. Null when there is no box or a dialog stands in its place.
    internal static Box? Read(IReadOnlyList<string> rows)
    {
        var last = rows.Count - 1;
        while (last >= 0 && rows[last].Trim().Length == 0) { last--; }
        var top = last;
        while (top >= 0 && !rows[top].StartsWith('›')) { top--; }
        if (top < 0 || last - top > 16 || Enumerable.Range(top, last - top + 1).Any(r => Dialog.Any(d => rows[r].Contains(d, StringComparison.OrdinalIgnoreCase))))
            return null;
        var end = top;
        while (end < last && rows[end + 1].Trim().Length > 0) { end++; }
        var lines = Enumerable.Range(top, end - top + 1).Select(r => (r == top ? rows[r][1..] : rows[r]).Trim()).ToList();
        var empty = Enumerable.Range(end + 1, last - end).Any(r => rows[r].Contains("? for shortcuts", StringComparison.Ordinal));
        return new Box(lines, empty);
    }

    // How many characters of the words the box's rows hold, in order; a space of the words may go unshown only where a row
    // wraps. -1 when the rows are not a start of the words.
    internal static int Held(IReadOnlyList<string> lines, string words)
    {
        var at = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            if (i > 0 && at < words.Length && words[at] == ' ') { at++; }
            if (at + lines[i].Length > words.Length || string.CompareOrdinal(words, at, lines[i], 0, lines[i].Length) != 0) { return -1; }
            at += lines[i].Length;
        }
        return at;
    }

    // Codex records each user turn as a history.jsonl line and a user_message in a rollout under sessions/; any new one of
    // those, or any new rollout file, means something was submitted.
    internal static int Submissions(string? codexHome)
    {
        if (codexHome is null) { return 0; }
        var history = Path.Combine(codexHome, "history.jsonl");
        var sessions = Path.Combine(codexHome, "sessions");
        var count = File.Exists(history) ? Text(history).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length : 0;
        if (Directory.Exists(sessions))
        {
            foreach (var file in Directory.EnumerateFiles(sessions, "*", SearchOption.AllDirectories))
            {
                count += Text(file).Split("\"user_message\"").Length;
            }
        }
        return count;
    }

    internal static Verdict Execute(string words, TextWriter output, Func<string, bool, IReadOnlyList<string>> inject, Action<int> sleep, string? codexHome, int rounds = Rounds)
    {
        IReadOnlyList<string> Screen() => [.. inject("", true).Where(l => l.StartsWith("row ", StringComparison.Ordinal))
            .Select(l => Encoding.UTF8.GetString(Convert.FromBase64String(l[4..])))];
        Verdict Fail(string reason, IReadOnlyList<string> rows, int presses)
        {
            foreach (var row in rows) output.WriteLine($"| {row}");
            return new Verdict(false, reason, presses);
        }
        static string Send(string text, int submit) => $"send {Convert.ToBase64String(Encoding.UTF8.GetBytes(text))} {submit} 0 200\n";

        IReadOnlyList<string> rows = [];
        for (var wait = 0; wait < 90 && Read(rows) is not { Empty: true }; wait++) { sleep(1000); rows = Screen(); }
        if (Read(rows) is not { Empty: true }) return Fail("not-ready", rows, 0);
        var before = Submissions(codexHome);
        inject(Header + "\n" + Send(words, 0), false);
        sleep(1000);
        rows = Screen();
        if (Read(rows) is not { Empty: false } typed || Held(typed.Lines, words) != words.Length) return Fail("not-typed", rows, 0);
        // The wrapped case must really wrap (three rows or more) and the short one must not.
        if (rounds == Rounds ? typed.Lines.Count < 3 : typed.Lines.Count != 1) return Fail("not-laid-out", rows, 0);
        for (var press = 1; press <= rounds; press++)
        {
            inject(Header + "\n" + Send("", 4), false);
            sleep(500);
            rows = Screen();
            var box = Read(rows);
            if (box is null) return Fail("box-lost", rows, press);
            if (Submissions(codexHome) != before || (box.Empty && rows.Any(r => r.Contains(words[..20], StringComparison.Ordinal))))
                return Fail("submitted", rows, press);
            if (box.Empty) return new Verdict(true, "cleared", press);
            if (Held(box.Lines, words) < 0) return Fail("not-a-start", rows, press);
            output.WriteLine($"press {press}: {box.Content.Length} chars left");
        }
        return Fail("not-cleared", rows, rounds);
    }

    // Read alongside Codex, which may still hold the file open.
    static string Text(string path)
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadToEnd();
    }

    static IReadOnlyList<string> Inject(string injector, int pid, string script, bool screen)
    {
        var start = new ProcessStartInfo(injector)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        start.ArgumentList.Add(pid.ToString(CultureInfo.InvariantCulture));
        if (screen) start.ArgumentList.Add("--screen");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("the injector did not start");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.StandardInput.Write(script);
        process.StandardInput.Close();
        if (!process.WaitForExit(60_000))
        {
            process.Kill(entireProcessTree: true);
            throw new InvalidOperationException("the injector did not finish");
        }
        var lines = stdout.GetAwaiter().GetResult().Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"the injector failed (exit {process.ExitCode}): {string.Join(" ", lines)} {stderr.GetAwaiter().GetResult()}");
        return lines;
    }
}
