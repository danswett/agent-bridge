using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class ClaudeTypingProbe
{
    internal const string Usage = """
          claude-typing-probe --target-pid PID --injector EXE [--sizes 400,1000,4500]
                              [--chunk 100] [--pause-ms 40]
              Manual probe: synthetic text in YOUR OWN disposable Claude/Codex console only.
              Never submits Enter; reads the screen and clears the box after each probe and on normal exit.
              Build the injector first: dotnet build src/AgentBridge.Injector -c Release.
        """;

    [QualityCommand("claude-typing-probe", Usage, 12)]
    internal static int Run(IReadOnlyList<string> args, TextWriter output) =>
        Run(args, output, Console.Error, (injector, pid, script, screen, failure) =>
            InjectAsync(injector, pid, script, screen, failure).GetAwaiter().GetResult(), Thread.Sleep);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, TextWriter error,
        Func<string, int, string, bool, Action<int>, IReadOnlyList<string>> inject, Action<int> sleep)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is not ("--target-pid" or "--injector" or "--sizes" or "--chunk" or "--pause-ms")
                || i + 1 == args.Count || !options.TryAdd(args[i], args[++i]))
                throw new ArgumentException(Usage);
        }
        int Number(string value, int minimum) =>
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= minimum
                ? n : throw new ArgumentException(Usage);
        var pid = Number(options.GetValueOrDefault("--target-pid") ?? "", 1);
        var injector = options.GetValueOrDefault("--injector");
        if (string.IsNullOrWhiteSpace(injector)) throw new ArgumentException(Usage);
        var sizes = (options.GetValueOrDefault("--sizes") ?? "400,1000,4500").Split(',').Select(s => Number(s, 1)).ToArray();
        var chunk = Number(options.GetValueOrDefault("--chunk") ?? "100", 1);
        var pause = Number(options.GetValueOrDefault("--pause-ms") ?? "40", 0);
        var failed = false;
        Execute(sizes, chunk, pause, output, (script, screen) => inject(injector, pid, script, screen, code =>
        {
            error.WriteLine($"claude-typing-probe: the injector failed (exit {code}); continuing probes and clearing");
            failed = true;
        }), sleep);
        return failed ? 1 : 0;
    }

    static string B64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
    static string Plan(IEnumerable<string> pieces, int pause) =>
        "agent-bridge-keys 2\n" + string.Concat(pieces.Select(p => $"send {B64(p)} 0 0 {pause}\n"));

    internal static void Execute(int[] sizes, int chunk, int pause, TextWriter output,
        Func<string, bool, IReadOnlyList<string>> inject, Action<int> sleep)
    {
        void Clear()
        {
            var clear = Plan(Enumerable.Repeat(new string('\u0015', 4), 40), 80);
            for (var i = 0; i < 4; i++) inject(clear, false);
        }
        void Probe(string label, IEnumerable<string> pieces, int delay)
        {
            inject(Plan(pieces, delay), false);
            sleep(800);
            var rows = inject("", true).Where(line => line.StartsWith("row ", StringComparison.OrdinalIgnoreCase))
                .Select(line => Encoding.UTF8.GetString(Convert.FromBase64String(line[4..]))).ToArray();
            output.WriteLine(Summarize(label, rows));
            Clear();
        }
        try
        {
            foreach (var size in sizes)
            {
                var count = (int)Math.Ceiling(size / 7.0);
                var text = string.Concat(Enumerable.Range(1, count).Select(i => $"[{i:0000}]-"))[..size];
                output.WriteLine($"-- {size} characters, last marker [{count:0000}]");
                Probe("one burst", [text], 0);
                Probe($"chunks {chunk}/{pause}", Enumerable.Range(0, (size - 1) / chunk + 1)
                    .Select(i => text.Substring(i * chunk, Math.Min(chunk, size - i * chunk))), pause);
            }
        }
        finally { Clear(); }
    }

    internal static string Summarize(string label, IReadOnlyList<string> rows)
    {
        var last = -1;
        for (var i = 0; i < rows.Count; i++)
            if (Regex.IsMatch(rows[i], "^\u2500{10,}")) last = i;
        var joined = "";
        var placeholder = false;
        // A long box can scroll its top rule away; only inspect marker rows above the final rule.
        for (var r = last - 1; last >= 0 && r >= Math.Max(0, last - 30); r--)
        {
            if (rows[r].Contains("Pasted text #", StringComparison.OrdinalIgnoreCase)) { placeholder = true; continue; }
            if (!Regex.IsMatch(rows[r], @"^(>|\s)\s?[\[\]0-9-]+$|^>\s*$")) break;
            var row = rows[r];
            joined = (row.Length > 2 ? row[2..] : "") + joined;
        }
        var markers = Regex.Matches(joined, @"\[(\d{4})\]").Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
        return string.Format(CultureInfo.InvariantCulture, "{0,-14} placeholder={1,-5} first={2,4} last={3,4} markers={4}",
            label, placeholder, markers.Length == 0 ? null : markers[0], markers.Length == 0 ? null : markers[^1], markers.Length);
    }

    static async Task<IReadOnlyList<string>> InjectAsync(string injector, int pid, string script, bool screen, Action<int> failure)
    {
        var start = new ProcessStartInfo(injector)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        start.ArgumentList.Add(pid.ToString(CultureInfo.InvariantCulture));
        if (screen) start.ArgumentList.Add("--screen");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("the injector did not start");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.StandardInput.WriteAsync(script.AsMemory(), deadline.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(deadline.Token);
            await stderr;
            if (process.ExitCode != 0) failure(process.ExitCode);
            return (await stdout).Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        }
        catch (OperationCanceledException)
        {
            throw new InvalidOperationException("the injector did not finish");
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
        }
    }
}
