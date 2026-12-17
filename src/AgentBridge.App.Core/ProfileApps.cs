using System.Diagnostics;
using System.Globalization;

namespace AgentBridge.App.Core;

// #7004: other profiles' apps, as an update of the whole installation reaches them. Which run is
// read from this installation's processes (PackageProcesses.Apps), never from a name a casing
// could hide; each is asked to quit through a request in its own profile's folder and a named
// event, and answers beside the request: nothing, and it quits at once on its UI thread, or why
// not (UpdateQuit.Refusal), in plain words. Started again after.
public interface IProfileApps
{
    // Each other running app's profile; null for one that cannot be asked (unreadable, a demo).
    IReadOnlyList<string?> Open();
    // Null once it has quit; else why it did not, in plain words.
    Task<string?> QuitForUpdateAsync(string profile, string profileFolder, CancellationToken ct);
    void Start(string profile);
}

// A request the asked app has taken: its nonce, and the time by which its answer must be sent.
public sealed record QuitRequest(string Nonce, DateTime AnswerBy);

public sealed class ProfileApps(Func<string> appExe, Func<IReadOnlyList<string?>> open) : IProfileApps
{
    const string RequestFile = "app.update-quit.request";
    // Each ask's answer has its own file, named by its nonce, and is published there whole, never
    // over another: the asked app's answer, or the asker's closing it on giving up. Whichever lands
    // first stands, so an acceptance can never arrive after the update stopped waiting for it.
    const string AnswerPrefix = "app.update-quit.answer.";
    const string Stopped = "the update stopped waiting for its answer";
    // An asked app answers only this long before the asker stops waiting, so a late answer never
    // quits an app the update has already given up on and will not start again.
    static readonly TimeSpan Margin = TimeSpan.FromSeconds(3);
    public TimeSpan AnswerWait { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan ExitWait { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(100);

    // Lower case, so however the app's profile was typed on its command line, the asker finds it.
    public static string QuitEventName(string profile) => $@"Local\AgentBridgeApp.{profile.ToLowerInvariant()}.update-quit";

    public IReadOnlyList<string?> Open() => open();

    bool Running(string profile) => open().Any(p => string.Equals(p, profile, StringComparison.OrdinalIgnoreCase));

    public async Task<string?> QuitForUpdateAsync(string profile, string profileFolder, CancellationToken ct)
    {
        // Given up before asking: nothing is signalled, so nothing can take a request.
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || !EventWaitHandle.TryOpenExisting(QuitEventName(profile), out var signal)) { return "it is a version that cannot be asked to close for an update"; }
        using (signal)
        {
            var nonce = Guid.NewGuid().ToString("N");
            var request = Path.Combine(profileFolder, RequestFile);
            var answer = AnswerPath(profileFolder, nonce);
            var answerBy = DateTime.UtcNow + AnswerWait - (AnswerWait > Margin * 2 ? Margin : TimeSpan.Zero);
            // The asker waits past the answer-by time the app is held to, so an answer sent in time is read.
            var until = answerBy + (AnswerWait > Margin * 2 ? Margin : TimeSpan.Zero);
            try
            {
                Sweep(profileFolder);
                Write(request, string.Create(CultureInfo.InvariantCulture, $"{nonce} {answerBy.Ticks}"));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "its profile's folder could not be written to ask it"; }
            try
            {
                signal.Set();
                while (true)
                {
                    if (Read(answer) is { } text)
                    {
                        Delete(answer);
                        var why = text.StartsWith(nonce + "\n", StringComparison.Ordinal) ? Plain(text[(nonce.Length + 1)..]) : "its answer could not be read";
                        if (why.Length > 0) { return why; }
                        break;
                    }
                    // Given up, or out of time: this ask's answer is closed, unless the app's answer is
                    // already there, which is then read. Left closed, so a later answer finds it taken.
                    // Not closed (the folder failing) and nothing read: the app could still accept, so
                    // it stays in view, closing again, as long as an accepted exit is waited out.
                    if (ct.IsCancellationRequested || DateTime.UtcNow >= until)
                    {
                        bool? closed;
                        try { closed = Publish(answer, ""); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { closed = null; }
                        if (closed == true)
                        {
                            ct.ThrowIfCancellationRequested();
                            return $"it did not answer within {AnswerWait.TotalSeconds:0} seconds";
                        }
                        // Never closed, or answered but never readable: it may have accepted, so its
                        // exit is waited out (and it is started again if it quit).
                        if (DateTime.UtcNow >= until + ExitWait) { break; }
                    }
                    await Task.Delay(Poll, CancellationToken.None);
                }
            }
            finally { Delete(request); }            // Accepted: waited out even if the update is given up meanwhile, so recovery finds it gone and starts it again.
            var gone = DateTime.UtcNow + ExitWait;
            while (Running(profile))
            {
                if (DateTime.UtcNow >= gone) { return $"it agreed to close but was still open {ExitWait.TotalSeconds:0} seconds later"; }
                await Task.Delay(Poll, CancellationToken.None);
            }
            return null;
        }
    }
    public void Start(string profile)
    {
        var start = new ProcessStartInfo(appExe()) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "--profile", profile, "--background" }) { start.ArgumentList.Add(a); }
        Process.Start(start)?.Dispose();
    }

    // The asked app's side: the request waiting in its own profile's folder, taken once (renamed to
    // its own name first, so two takers never both have it), only while its asker still waits.
    public static QuitRequest? TakeRequest(string profileFolder, DateTime? now = null)
    {
        if (Claim(Path.Combine(profileFolder, RequestFile)) is not { } claimed) { return null; }
        var parts = Read(claimed)?.Trim().Split(' ');
        Delete(claimed);
        return parts is [{ Length: 32 } nonce, var by] && nonce.All(char.IsAsciiHexDigitLower)
            && long.TryParse(by, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            && (now ?? DateTime.UtcNow).Ticks < ticks ? new QuitRequest(nonce, new DateTime(ticks, DateTimeKind.Utc)) : null;
    }

    // What was answered: an acceptance the asker can no longer see (it stopped waiting, or its answer
    // could not be published) is a refusal, since that asker would not start the app again. Quit
    // only when this returns null.
    public static string? Answer(string profileFolder, QuitRequest request, string? why, DateTime? now = null) =>
        Answer(profileFolder, request, why, () => now ?? DateTime.UtcNow);

    internal static string? Answer(string profileFolder, QuitRequest request, string? why, Func<DateTime> clock)
    {
        if (request.Nonce is not { Length: 32 } nonce || !nonce.All(char.IsAsciiHexDigitLower)) { throw new ArgumentException("not a taken request", nameof(request)); }
        if (why is null && clock() >= request.AnswerBy) { why = Stopped; }
        try
        {
            if (!Publish(AnswerPath(profileFolder, nonce), nonce + "\n" + (why ?? ""))) { return why ?? Stopped; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return why ?? "its answer could not be written"; }
        // Published only after its deadline (held up between the two): its asker may have stopped
        // waiting, unable to close its answer, or had it swept. One still waiting sees it agree, then
        // not close, and refuses the update; nothing is quit unseen.
        return why is null && clock() >= request.AnswerBy ? Stopped : why;
    }

    static string AnswerPath(string profileFolder, string nonce) => Path.Combine(profileFolder, AnswerPrefix + nonce);

    // Closed answers are left for any late answer to find taken; ones an hour old are long past use.
    static readonly TimeSpan SweepAge = TimeSpan.FromHours(1);
    static void Sweep(string profileFolder)
    {
        foreach (var file in Directory.EnumerateFiles(profileFolder, AnswerPrefix + "*"))
        {
            if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow - SweepAge) { Delete(file); }
        }
    }

    // The file renamed to a name only this caller knows, or null when another took it first.
    static string? Claim(string path)
    {
        var claimed = path + "." + Guid.NewGuid().ToString("N") + ".taken";
        try { File.Move(path, claimed); return claimed; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
    // Another process's words, shown and logged here: one line, no control characters, bounded.
    static string Plain(string why)
    {
        var line = new string([.. why.Where(c => !char.IsControl(c))]).Trim();
        return line.Length > 200 ? line[..200] : line;
    }

    // Bounded: the other side's words are a line, never a file to load whole.
    static string? Read(string path)
    {
        try
        {
            using var reader = new StreamReader(path);
            var buffer = new char[4096];
            return new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static void Write(string path, string text)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, text);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    // Published whole and never over another: false when something is already there.
    static bool Publish(string path, string text)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, text);
            File.Move(temp, path, overwrite: false);
            return true;
        }
        catch (IOException) when (File.Exists(path)) { return false; }
        finally { Delete(temp); }
    }
}
