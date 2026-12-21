using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Host.Core.Diagnostics;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core.Feedback;

// #7765 (owner ruling, Dec 16): an automatic crash report says which of the app's own methods the error passed
// through. Every crash group triaged before this had an exception type and a code and nothing to tell two of them
// apart or to find the code by (#7732, #7529, #7605, #7606).
// A frame is named only by identity: its method is declared in an assembly this process handed over as its own
// (JournalIdentifiers.Trust), and what is kept is that type's and method's metadata name. Nothing is read from the
// exception's message, its data, its ToString or its stack text, and no file or line is looked up, so no path,
// argument, prompt or title can be in a name. A run of anything else (the runtime, WinUI, a library) is one
// "[external]". What a stored marker says is checked again by grammar before it is sent (Kept): the next start may
// be another version, whose own names differ, so identity cannot be asked twice.
public static partial class CrashFrames
{
    public const int Max = 20;
    public const string External = "[external]";
    // A method of the app's own whose name is not sent. The sender refuses a whole report, for good, when any string in it reads
    // like the name of a secret (FeedbackSender.LooksSensitive: "token", "password", ...), and a method may honestly be named so
    // (RefreshToken). Sent as its name, that frame cost the report of the very crash it was in (#7981 review, P2); sent as
    // "[external]" it would say the code was not ours. This says it was, and no more.
    public const string Unnamed = "[app]";
    // As many exceptions of a chain as RunMarker.DescribeCrash follows.
    const int MaxErrors = 16;
    const int MaxName = 2 * JournalContract.MaxIdentifier + 1;

    static CrashFrames()
    {
        ExceptionShape.TrustProduct();
        JournalIdentifiers.Trust(typeof(CrashFrames).Assembly);
    }

    // The app's own executable, handed over by the app: by the assembly it is, never by a name.
    public static void Trust(Assembly app) => JournalIdentifiers.Trust(app);

    // The frames of the exception and then of the exceptions inside it, outermost first, at most Max.
    public static IReadOnlyList<string> Of(Exception? error) =>
        Of(error, item => new StackTrace(item, fNeedFileInfo: false).GetFrames().Select(frame => frame.GetMethod()));

    // Never throws: RunMarker.RecordCrash reads this while it records the crash, so a failure here keeps the frames
    // read so far, and the crash's type and code are still recorded (#5847).
    internal static IReadOnlyList<string> Of(Exception? error, Func<Exception, IEnumerable<MethodBase?>> methodsOf)
    {
        var frames = new List<string>();
        if (error is null) { return frames; }
        try
        {
            List<Exception> errors = [error];
            for (var index = 0; index < errors.Count; index++)
            {
                if (errors[index] is AggregateException aggregate) { errors.AddRange(aggregate.InnerExceptions.Take(MaxErrors - errors.Count)); }
                else if (errors[index].InnerException is { } inner && errors.Count < MaxErrors) { errors.Add(inner); }
            }
            foreach (var item in errors)
            {
                foreach (var method in methodsOf(item))
                {
                    var name = JournalIdentifiers.FrameOf(method) is { } ours && IsName($"{ours.Type}.{ours.Method}")
                        ? Sendable($"{ours.Type}.{ours.Method}") : External;
                    if (IsMarker(name) && frames.Count > 0 && frames[^1] == name) { continue; }
                    if (frames.Count == Max) { return frames; }
                    frames.Add(name);
                }
            }
        }
        catch (Exception) { }
        return frames;
    }

    // What a marker stored, as it may be sent: every entry a name of ours, "[app]" (a name of ours the sender would refuse,
    // stored so or found so now: the next start may be a version whose sender reads more names as secrets) or "[external]";
    // anything else read as "[external]"; a run of either marker as one; at most Max. Null when no name of ours is left:
    // nothing worth sending.
    public static IReadOnlyList<string>? Kept(IEnumerable<string?>? stored)
    {
        if (stored is null) { return null; }
        var frames = new List<string>();
        foreach (var entry in stored)
        {
            var name = entry == Unnamed ? Unnamed : entry is not null && entry != External && IsName(entry) ? Sendable(entry) : External;
            if (IsMarker(name) && frames.Count > 0 && frames[^1] == name) { continue; }
            if (frames.Count == Max) { break; }
            frames.Add(name);
        }
        return frames.Any(f => !IsMarker(f)) ? frames : null;
    }

    static bool IsMarker(string name) => name is External or Unnamed;

    // The name, or "[app]" when the sender's own scan would take it for the name of a secret and refuse the report. The same
    // question the sender asks of every string (FeedbackSender.HasSensitiveText), asked first, so a frame can never be why a
    // report is not sent. An error or timeout in the scan counts as a hit there, and so here.
    static string Sendable(string name) => FeedbackRedactor.MentionsSensitiveField(name) ? Unnamed : name;

    // A bundle's Frames exactly as Kept would write it.
    public static bool IsAllowed(JsonElement frames)
    {
        if (frames.ValueKind != JsonValueKind.Array || frames.GetArrayLength() is 0 or > Max) { return false; }
        var listed = new List<string?>();
        foreach (var entry in frames.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String) { return false; }
            listed.Add(entry.GetString());
        }
        return Kept(listed) is { } kept && kept.SequenceEqual(listed);
    }

    public static bool IsName(string? name) => name == External
        || name is { Length: > 0 and <= MaxName } && NamePattern().IsMatch(name);

    // Our namespaces only, in the journal's identifier grammar (letters, digits and the compiler's _ < > | $), dotted;
    // a constructor's ".ctor" or ".cctor" last. No space, slash, backslash, colon or quote can be in one.
    [GeneratedRegex(@"^AgentBridge(\.[A-Za-z0-9_<>|$]+)+(\.\.c?ctor)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();
}
