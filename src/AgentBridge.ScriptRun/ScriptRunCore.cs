using System.Text;

namespace AgentBridge.ScriptRun;

// The host's answer to scripts.admit: the admission id, the script's own protected credential file (a name, never a path) and
// Pinned: the files the host pinned for this task, launcher first (then the child program, then its script, if it has one).
public sealed record Admission(Guid Id, string File, IReadOnlyList<string> Pinned);

public sealed class HostUnavailableException : Exception;
public sealed class HostRefusedException : Exception;

// The three things the launcher touches, behind ports so the order and secrecy rules are tested with fakes (the real ones are the next slice).
public interface IHostPort
{
    Task<Admission> AdmitAsync(string name, int version, CancellationToken ct);
    Task FinishedAsync(Guid admission, int exit, CancellationToken ct);
}

public interface ITokenSource
{
    // The token's bytes (the caller zeroes them), or null when the file cannot be read.
    byte[]? Read(string file);
}

public interface IChildStarter
{
    // Starts the program with exactly this environment block (Unicode, sorted, double-null terminated) and returns once it runs: the block is zeroed on return.
    IChildProcess Start(string program, IReadOnlyList<string> arguments, char[] environment);
}

public interface IChildProcess : IDisposable
{
    // The child's exit code, once it has ended.
    Task<int> WaitAsync(CancellationToken ct);
}

public sealed record ChildCommand(string Name, string Program, IReadOnlyList<string> Arguments, string? Script = null);

// `script-run <name> -- <absolute program> [args]`: the same allow-list the host pins the task's action with (ScriptTaskXml), so the launcher refuses exactly what the pin
// refuses (a fully qualified program on its own, or pwsh / powershell with -NoProfile, -NonInteractive and -File <fully qualified script>) and no file goes unpinned.
public static class CommandLine
{
    static readonly HashSet<string> Interpreters = new(["pwsh.exe", "powershell.exe"], StringComparer.OrdinalIgnoreCase);
    // Programs that run a script or another program from their surroundings (a profile, cmd's AutoRun), so never a program on their own. The pin has the same list.
    static readonly HashSet<string> ScriptHosts = new(["cmd.exe", "wscript.exe", "cscript.exe", "mshta.exe", "pwsh.exe", "powershell.exe", "powershell_ise.exe", "rundll32.exe",
        "regsvr32.exe", "msiexec.exe", "conhost.exe", "wsl.exe", "bash.exe", "sh.exe", "python.exe", "pythonw.exe", "py.exe", "node.exe", "perl.exe", "ruby.exe", "java.exe",
        "javaw.exe", "dotnet.exe"], StringComparer.OrdinalIgnoreCase);

    // A program run on its own (#4643): a real .exe name, so Windows adds no extension and drops no trailing dot or space, with no ~ short-name alias, and no script host.
    static bool Standalone(string file) => file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !file.Contains('~') && !ScriptHosts.Contains(file);
    static readonly HashSet<string> PlainSwitches = ["nologo", "mta", "sta"];
    static readonly HashSet<string> ValuedSwitches = ["executionpolicy", "windowstyle"];

    public static ChildCommand? Parse(IReadOnlyList<string> args)
    {
        if (args.Count < 3 || args[1] != "--" || !ValidName(args[0]) || !Pinnable(args[2])) { return null; }
        var program = args[2];
        var rest = args.Skip(3).ToList();
        var file = program[(program.LastIndexOfAny(['\\', '/']) + 1)..];
        if (!Interpreters.Contains(file)) { return rest.Count == 0 && Standalone(file) ? new(args[0], program, rest) : null; }
        bool noProfile = false, nonInteractive = false;
        for (var i = 0; i < rest.Count; i++)
        {
            if (rest[i].Length < 2 || rest[i][0] is not ('-' or '/')) { return null; }
            var name = rest[i][1..].ToLowerInvariant();
            if (name.Length <= 4 && "file".StartsWith(name, StringComparison.Ordinal))
            {
                return noProfile && nonInteractive && i + 1 < rest.Count && Pinnable(rest[i + 1]) ? new(args[0], program, rest, rest[i + 1]) : null;
            }
            if (name == "noprofile") { noProfile = true; }
            else if (name == "noninteractive") { nonInteractive = true; }
            else if (ValuedSwitches.Contains(name)) { i++; }
            else if (!PlainSwitches.Contains(name)) { return null; }
        }
        return null;
    }

    static bool ValidName(string name) => name is { Length: >= 1 and <= 64 } && name is not ("." or "..") && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    // A Windows drive path with no environment variable, wildcard, stream, control character or relative segment (decided the same on every platform).
    static bool Pinnable(string? path) => !string.IsNullOrWhiteSpace(path) && path.Length is > 3 and <= 260 && char.IsAsciiLetter(path[0]) && path[1] == ':'
        && path[2] is '\\' or '/' && path.IndexOfAny(['%', '$', '*', '?', '<', '>', '|', '"'], 2) < 0 && !path.Any(char.IsControl) && path.IndexOf(':', 2) < 0
        && !path[3..].Split('\\', '/').Any(s => s is "." or "..");

    // A task action's Arguments line, split the way the scheduler hands it to the program (quotes group, spaces separate).
    public static List<string>? Tokens(string line)
    {
        // Windows' CommandLineToArgvW reads a backslash-quote as a literal quote; anything that could read differently here pins nothing (#4524).
        if (line.Contains("\\\"", StringComparison.Ordinal)) { return null; }
        var tokens = new List<string>();
        var i = 0;
        while (i < line.Length)
        {
            if (char.IsWhiteSpace(line[i])) { i++; continue; }
            if (line[i] == '"')
            {
                var close = line.IndexOf('"', i + 1);
                if (close < 0 || (close + 1 < line.Length && !char.IsWhiteSpace(line[close + 1]))) { return null; }
                tokens.Add(line[(i + 1)..close]);
                i = close + 1;
                continue;
            }
            var start = i;
            while (i < line.Length && !char.IsWhiteSpace(line[i]))
            {
                if (line[i] == '"') { return null; }
                i++;
            }
            tokens.Add(line[start..i]);
        }
        return tokens;
    }
}

public sealed class Launcher(IHostPort host, ITokenSource tokens, IChildStarter starter, TextWriter error)
{
    public const int Version = 1;
    // A refusal's exit code; a child that itself exits with it is mapped to 1, so the two never mix.
    public const int Refusal = 125;
    const string TokenVariable = "AGENT_BRIDGE_TOKEN";

    public async Task<int> RunAsync(IReadOnlyList<string> args, IReadOnlyDictionary<string, string> environment, CancellationToken ct)
    {
        if (CommandLine.Parse(args) is not { } command) { return Refuse("bad-command"); }
        Admission admission;
        // Every way out is a closed code (#4643): an unreachable, silent or cancelled host is unavailable; anything else it does is a refusal.
        try { admission = await host.AdmitAsync(command.Name, Version, ct); }
        catch (Exception e) { return Refuse(e is HostUnavailableException or IOException or TimeoutException or OperationCanceledException ? "host-unavailable" : "refused"); }
        // What the OS handed this process must be exactly what the host pinned (the same program and script), or nothing runs. The host's list is the action's files
        // first (launcher, program, script) and then any the person added, so only those leading entries are compared.
        var expected = command.Script is null ? 2 : 3;
        if (admission.Pinned.Count < expected || !Same(admission.Pinned[1], command.Program) || command.Script is { } script && !Same(admission.Pinned[2], script)) { return Refuse("refused"); }
        // The token is read only after the host has admitted this caller, held as bytes, written straight into the child's environment block and zeroed on every path.
        byte[]? token;
        try { token = tokens.Read(admission.File); }
        catch (Exception) { token = null; }
        if (token is null) { return Refuse("refused"); }
        char[]? block = null;
        IChildProcess child;
        try
        {
            block = Environment(environment, token);
            child = starter.Start(command.Program, command.Arguments, block);
        }
        catch (Exception) { return Refuse("bad-command"); }
        finally
        {
            // Before the wait: the token is in this process only while the child is being started (design section 5).
            Array.Clear(token);
            if (block is not null) { Array.Clear(block); }
        }
        int exit;
        using (child)
        {
            // A wait that fails is no refusal (the child ran) and its outcome is unknown.
            try { exit = await child.WaitAsync(ct); }
            catch (Exception) { return 1; }
        }
        // The host hears how it ended, best effort: a lost message is not a refusal and changes nothing.
        try { await host.FinishedAsync(admission.Id, exit, ct); }
        catch (Exception) { }
        return exit == Refusal ? 1 : exit;
    }

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    int Refuse(string code)
    {
        error.WriteLine(code);
        return Refusal;
    }

    // The task's environment minus every AGENT_BRIDGE_* variable, plus the token, sorted, Unicode, double-null terminated; the token goes from its bytes into the block.
    static char[] Environment(IReadOnlyDictionary<string, string> environment, byte[] token)
    {
        var entries = environment.Where(p => !p.Key.StartsWith("AGENT_BRIDGE_", StringComparison.OrdinalIgnoreCase)).Select(p => (p.Key, (string?)p.Value))
            .Append((TokenVariable, null)).OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).ToList();
        // Pinned, so the collector never moves it and leaves a copy of the token behind.
        var block = GC.AllocateArray<char>(entries.Sum(p => p.Key.Length + 1 + (p.Item2?.Length ?? token.Length) + 1) + 1, pinned: true);
        var at = 0;
        foreach (var (key, value) in entries)
        {
            key.CopyTo(0, block, at, key.Length);
            at += key.Length;
            block[at++] = '=';
            if (value is null) { foreach (var b in token) { block[at++] = (char)b; } }
            else { value.CopyTo(0, block, at, value.Length); at += value.Length; }
            block[at++] = '\0';
        }
        block[at] = '\0';
        return block;
    }
}
