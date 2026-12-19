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

    internal sealed record Box(IReadOnlyList<string> Lines, bool Empty) { public string Content => string.Join(' ', Lines); }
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
        // A console of Codex's own, with this environment (CODEX_HOME, the dummy key); Codex starts only once it is 100x30.
        using var console = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c \"mode con: cols=100 lines=30 && {codex}\"")
        {
            UseShellExecute = true, WorkingDirectory = cwd,
        }) ?? throw new InvalidOperationException("Codex did not start");
        try
        {
            var verdict = Execute(words, output, (script, screen) => Inject(injector, console.Id, script, screen), Thread.Sleep,
                codexHome, name == "codex-clear-short" ? 1 : Rounds, () => Shutdown(console));
            output.WriteLine($"codex-clear-lab {name}: {(verdict.Passed ? "pass" : "FAIL")} {verdict.Reason} presses={verdict.Presses}");
            return verdict.Passed ? 0 : 1;
        }
        finally { if (!console.HasExited) { console.Kill(entireProcessTree: true); console.WaitForExit(10_000); } }
    }

    // Only a disposable GitHub-hosted Windows runner with its own CODEX_HOME inside RUNNER_TEMP, checked before anything starts.
    internal static bool Allowed(Func<string, string?> env, bool windows)
    {
        var temp = env("RUNNER_TEMP");
        var home = env("CODEX_HOME");
        return windows && env("GITHUB_ACTIONS") == "true" && env("RUNNER_ENVIRONMENT") == "github-hosted"
            && !string.IsNullOrEmpty(temp) && !string.IsNullOrEmpty(home) && Directory.Exists(home)
            && Path.GetFullPath(home).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(temp)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    // The Codex box as the host reads it (CodexComposer): from the last '›' row to the footer, which starts at the last blank
    // row; a blank row inside the draft stays as "", which Held rejects. Empty while "? for shortcuts" shows; null for a dialog.
    internal static Box? Read(IReadOnlyList<string> rows)
    {
        var last = rows.Count - 1;
        while (last >= 0 && rows[last].Trim().Length == 0) { last--; }
        var top = last;
        while (top >= 0 && !rows[top].StartsWith('›')) { top--; }
        if (top < 0 || last - top > 16 || Enumerable.Range(top, last - top + 1).Any(r => Dialog.Any(d => rows[r].Contains(d, StringComparison.OrdinalIgnoreCase))))
            return null;
        var end = last;
        while (end > top && rows[end].Trim().Length > 0) { end--; }
        end = end > top ? end - 1 : last;
        var lines = Enumerable.Range(top, end - top + 1).Select(r => (r == top ? rows[r][1..] : rows[r]).Trim()).ToList();
        var empty = Enumerable.Range(end + 1, last - end).Any(r => rows[r].Contains("? for shortcuts", StringComparison.Ordinal));
        return new Box(lines, empty);
    }

    // How many characters of the words the rows hold, in order (a space may go unshown only at a wrap); -1 if not a start.
    internal static int Held(IReadOnlyList<string> lines, string words)
    {
        var at = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Length == 0) { return -1; }
            if (i > 0 && at < words.Length && words[at] == ' ') { at++; }
            if (at + lines[i].Length > words.Length || string.CompareOrdinal(words, at, lines[i], 0, lines[i].Length) != 0) { return -1; }
            at += lines[i].Length;
        }
        return at;
    }

    // A user turn: a history.jsonl line, a new rollout, or a rollout UserMessage (0.165 on) or user_message (earlier), as CodexPrompts reads.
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
                var text = Text(file);
                count += text.Split("\"user_message\"").Length + text.Split("\"UserMessage\"").Length - 1;
            }
        }
        return count;
    }

    internal static Verdict Execute(string words, TextWriter output, Func<string, bool, IReadOnlyList<string>> inject, Action<int> sleep, string? codexHome,
        int rounds = Rounds, Func<bool>? shutdown = null)
    {
        IReadOnlyList<string> Screen() => [.. inject("", true).Where(l => l.StartsWith("row ", StringComparison.Ordinal))
            .Select(l => Encoding.UTF8.GetString(Convert.FromBase64String(l[4..])))];
        Verdict Fail(string reason, IReadOnlyList<string> rows, int presses) { foreach (var row in rows) output.WriteLine($"| {row}"); return new(false, reason, presses); }
        static string Send(string text, int submit) => $"send {Convert.ToBase64String(Encoding.UTF8.GetBytes(text))} {submit} 0 200\n";

        IReadOnlyList<string> rows = [];
        for (var wait = 0; wait < 90 && Read(rows) is not { Empty: true }; wait++) { sleep(1000); rows = Screen(); }
        if (Read(rows) is not { Empty: true }) return Fail("not-ready", rows, 0);
        var before = Submissions(codexHome);
        inject(Header + "\n" + Send(words, 0), false);
        sleep(1000);
        rows = Screen();
        if (Read(rows) is not { Empty: false } typed || Held(typed.Lines, words) != words.Length) return Fail("not-typed", rows, 0);
        // Wrapped: three rows or more, the first wider than an 80-column box allows. Short: one row.
        if (rounds == Rounds ? typed.Lines.Count < 3 || typed.Lines[0].Length <= 80 : typed.Lines.Count != 1) return Fail("not-laid-out", rows, 0);
        for (var press = 1; press <= rounds; press++)
        {
            inject(Header + "\n" + Send("", 4), false);
            sleep(500);
            rows = Screen();
            var box = Read(rows);
            if (box is null) return Fail("box-lost", rows, press);
            if (Submissions(codexHome) != before || (box.Empty && rows.Any(r => r.Contains(words[..20], StringComparison.Ordinal))))
                return Fail("submitted", rows, press);
            if (box.Empty) return Settled(press);
            if (Held(box.Lines, words) < 0) return Fail("not-a-start", rows, press);
            output.WriteLine($"press {press}: {box.Content.Length} chars left");
        }
        return Fail("not-cleared", rows, rounds);

        // Codex writes its rollout in the background: wait, shut it down so its writer flushes, and only then trust the count.
        Verdict Settled(int press)
        {
            for (var wait = 0; wait < 5; wait++) { sleep(1000); if (Submissions(codexHome) != before) return Fail("submitted", rows, press); }
            if (shutdown is not null && !shutdown()) output.WriteLine("codex-clear-lab: Codex did not close gracefully; the wait above is the only barrier");
            return Submissions(codexHome) != before ? Fail("submitted", rows, press) : new Verdict(true, "cleared", press);
        }
    }

    // Closing the console window gives Codex its close event, so it exits and flushes its rollout. False when it did not.
    static bool Shutdown(Process console)
    {
        if (console.HasExited) return true;
        console.Refresh();
        return console.CloseMainWindow() && console.WaitForExit(15_000);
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
        if (!process.WaitForExit(60_000)) { process.Kill(entireProcessTree: true); throw new InvalidOperationException("the injector did not finish"); }
        var lines = stdout.GetAwaiter().GetResult().Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"the injector failed (exit {process.ExitCode}): {string.Join(" ", lines)} {stderr.GetAwaiter().GetResult()}");
        return lines;
    }
}
