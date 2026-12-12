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

public sealed class ProfileApps(Func<string> appExe, Func<IReadOnlyList<string?>> open) : IProfileApps
{
    const string RequestFile = "app.update-quit.request";
    const string AnswerFile = "app.update-quit.answer";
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
        if (!OperatingSystem.IsWindows() || !EventWaitHandle.TryOpenExisting(QuitEventName(profile), out var signal)) { return "it is a version that cannot be asked to close for an update"; }
        using (signal)
        {
            var nonce = Guid.NewGuid().ToString("N");
            var request = Path.Combine(profileFolder, RequestFile);
            var answer = Path.Combine(profileFolder, AnswerFile);
            File.Delete(answer);
            var until = DateTime.UtcNow + AnswerWait;
            var answerBy = until - (AnswerWait > Margin * 2 ? Margin : TimeSpan.Zero);
            Write(request, string.Create(CultureInfo.InvariantCulture, $"{nonce} {answerBy.Ticks}"));
            try
            {
                signal.Set();
                while (true)
                {
                    if (Read(answer) is { } text && text.StartsWith(nonce + "\n", StringComparison.Ordinal))
                    {
                        if (Plain(text[(nonce.Length + 1)..]) is { Length: > 0 } why) { return why; }
                        break;
                    }
                    if (DateTime.UtcNow >= until)
                    {
                        if (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
                        return $"it did not answer within {AnswerWait.TotalSeconds:0} seconds";
                    }
                    // Given up: a request not yet taken is void at once, but one taken may still be
                    // answered within the margin, and an app that accepted is waited out below.
                    if (ct.IsCancellationRequested && until > DateTime.UtcNow + Margin)
                    {
                        Delete(request);
                        until = DateTime.UtcNow + Margin;
                    }
                    await Task.Delay(Poll, CancellationToken.None);
                }
            }
            finally { Delete(request); }
            // Accepted: waited out even if the update is given up meanwhile, so recovery finds it gone and starts it again.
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
        var start = new ProcessStartInfo(appExe()) { UseShellExecute = false };
        foreach (var a in new[] { "--profile", profile, "--background" }) { start.ArgumentList.Add(a); }
        Process.Start(start)?.Dispose();
    }

    // The asked app's side: the request waiting in its own profile's folder, taken once, and only
    // while its asker still waits for the answer.
    public static string? TakeRequest(string profileFolder, DateTime? now = null)
    {
        var path = Path.Combine(profileFolder, RequestFile);
        var parts = Read(path)?.Trim().Split(' ');
        Delete(path);
        return parts is [{ Length: 32 } nonce, var by] && nonce.All(char.IsAsciiHexDigitLower)
            && long.TryParse(by, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            && (now ?? DateTime.UtcNow).Ticks < ticks ? nonce : null;
    }

    public static void Answer(string profileFolder, string nonce, string? why) =>
        Write(Path.Combine(profileFolder, AnswerFile), nonce + "\n" + (why ?? ""));

    // Another process's words, shown and logged here: one line, no control characters, bounded.
    static string Plain(string why)
    {
        var line = new string([.. why.Where(c => !char.IsControl(c))]).Trim();
        return line.Length > 200 ? line[..200] : line;
    }

    static string? Read(string path)
    {
        try { return File.ReadAllText(path); }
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
}
