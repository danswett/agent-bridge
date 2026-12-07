using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery.Copilot;

// One log line for each answer to a Copilot form (#1123): the form's shape, how the session's
// screen read, the check that failed if one did, how long each stage took and how it ended.
// A refusal that could not be told apart from the log took a morning to trace. Never a word of
// the question, the screen or the answer, only counts, positions, names and times.
//
// Its shape is versioned (v=1), space-separated key=value pairs in a fixed order: keys are
// added at the end and never renamed or removed, so whatever reads it (#1132's feedback
// reports) keeps reading it.
public sealed partial class CopilotAnswerTrace(TimeProvider time, string request, string session)
{
    // The trace of the answer being delivered on this flow, if any: screen reads count against it.
    public static readonly AsyncLocal<CopilotAnswerTrace?> Current = new();

    readonly TimeProvider clock = time;
    readonly long started = time.GetTimestamp();
    long last = time.GetTimestamp();
    readonly List<(string Name, long Ms)> stages = [];
    readonly Lock gate = new();
    string? cli;
    string shape = "-";
    int fields;
    int reads, rereads, retries, taken, resumes;
    bool steady = true;
    string check = "none";
    string resume = "-";
    FormCheck? failedCheck;
    string agent = "unknown", questionType = "unknown";
    string[] kinds = [];
    int[] optionCounts = [];
    int shapeFields;

    // What became of a form left part answered (AnswerService.RecoverAsync), by these keys only.
    public const string ResumeResumed = "resumed";
    public const string ResumeGone = "gone";
    public const string ResumeHeld = "held";
    public const string ResumeRedone = "redone";
    public const string ResumeReplaced = "replaced";
    public const string ResumeStale = "stale";
    public const string ResumeUncancelled = "uncancelled";
    // Stopped before any key went into the field it stopped at: no Esc, the form left as it is.
    public const string ResumeLeft = "left";

    // The Copilot CLI the session started under, as its transcript's first event says.
    public void Cli(string? version) { lock (gate) { cli = version; } }

    // How many fields and of which kinds, with each list's number of options: "choice3+text".
    public void Form(CopilotForm form)
    {
        lock (gate)
        {
            fields = form.Fields.Count;
            shape = form.Fields.Count == 0 ? "-" : string.Join('+', form.Fields.Select(f =>
                $"{f.Kind.ToString().ToLowerInvariant()}{(f.Options.Count > 0 ? f.Options.Count.ToString(CultureInfo.InvariantCulture) : "")}"));
        }
    }

    public void Read() { lock (gate) { reads++; } }

    // The form did not show on a read, and the screen is read again before anything is said.
    public void Reread() { lock (gate) { rereads++; steady = false; } }

    // A write the worker refused because the screen changed, typed again once the form read the same.
    public void Retried() { lock (gate) { retries++; } }

    public void Taken(int count) { lock (gate) { taken = count; } }

    // A part-answered form typed into again from the field it stopped at.
    public void Resumed() { lock (gate) { resumes++; } }

    // Once redone, what became of the redo itself is kept with it ("redone-held"), never in its
    // place: a redo that ended held or resumed is not logged as one that went whole.
    public void Resume(string outcome)
    {
        lock (gate)
        {
            resume = resume == ResumeRedone || resume.StartsWith(ResumeRedone + "-", StringComparison.Ordinal) ? $"{ResumeRedone}-{outcome}" : outcome;
            // The form finished or asked afresh: a screen check that failed before no longer says
            // how it ended (the legacy check keeps it), and a redo's own failure sets it again.
            if (outcome is ResumeResumed or ResumeRedone) { failedCheck = null; }
        }
    }

    public void Failed(FormCheck failed, int row)
    {
        lock (gate) { failedCheck = failed; check = $"{CopilotFormScreen.Name(failed)}{(row >= 0 ? $"@{row.ToString(CultureInfo.InvariantCulture)}" : "")}"; }
    }

    internal void Observe(Session? value, string? requested)
    {
        lock (gate)
        {
            agent = value?.Agent switch { AgentKind.Copilot => "copilot", AgentKind.Claude => "claude", AgentKind.Codex => "codex", _ => "unknown" };
            // A stale answer would otherwise take the shape of whatever the session asks now.
            var asked = value?.Question is { } q && q.Id == requested ? q : null;
            questionType = asked?.Kind switch { QuestionKind.Form => "form", QuestionKind.Approval => "approval", _ => "unknown" };
            var observed = asked?.Fields.Take(64).ToArray() ?? [];
            shapeFields = observed.Length;
            kinds = observed.Select(f => f.Type switch
            {
                FieldType.Choice => "choice", FieldType.Multi => "multi", FieldType.Boolean => "boolean",
                FieldType.Text => "text", FieldType.Number => "number", _ => "unknown",
            }).ToArray();
            optionCounts = observed.Select(f => Math.Min(f.Options?.Count ?? 0, 1024)).ToArray();
        }
    }

    // The structured record has its own closed schema; no legacy string or result reason is copied.
    internal string Record(Guid key, string? pseudonym, DeliveryTimeline timeline, AnswerResult? result, string? hostVersion)
    {
        lock (gate)
        {
            var outcome = result?.Outcome switch
            {
                AnswerOutcome.Delivered => "delivered", AnswerOutcome.Refused => "refused", AnswerOutcome.Stale => "stale",
                AnswerOutcome.Busy => "busy", AnswerOutcome.Unconfirmed => "unconfirmed", _ => "failed",
            };
            var reason = outcome == "delivered" ? null
                : failedCheck is { } failed ? "form.not-shown." + CopilotFormScreen.Name(failed) : "answer." + outcome;
            var reached = timeline.AttemptStages();
            return JsonSerializer.Serialize(new
            {
                schema = "delivery-record/v1", v = 1,
                at = timeline.ReceivedUtc.UtcDateTime.ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fff'Z'", CultureInfo.InvariantCulture),
                request = key.ToString("D"), session = pseudonym, kind = "answer", agent,
                cliVersion = cli is { } version && VersionOnly().IsMatch(version) ? version : null,
                hostVersion = hostVersion is { } host && MachineHealth.IsVersion(host) ? host : null,
                shape = new { type = questionType, fields = shapeFields, kinds, options = optionCounts },
                reads = new { count = reads, reReads = rereads, steady },
                stages = new { received = 0, slot = reached.Slot, typed = reached.Typed, confirmed = reached.Confirmed },
                elapsed = timeline.Elapsed(), outcome, reason,
                // Only a Copilot form counts its fields as it goes, and the person may finish one at
                // the machine (Late), so even delivered it reports its own count; any other answer
                // types every field in one final part, so a typed one has done them all.
                fieldsDone = agent == "copilot" && questionType == "form" ? Math.Clamp(taken, 0, shapeFields)
                    : outcome == "delivered" || reached.Typed is not null ? shapeFields : 0,
            });
        }
    }

    // The time since the last stage, or since the trace began, under this stage's name.
    public void Stage(string name)
    {
        lock (gate)
        {
            var now = clock.GetTimestamp();
            stages.Add((name, (long)clock.GetElapsedTime(last, now).TotalMilliseconds));
            last = now;
        }
    }

    public string Line(AnswerResult? result)
    {
        lock (gate)
        {
            var total = (long)clock.GetElapsedTime(started).TotalMilliseconds;
            var line = new StringBuilder("answer-attempt v=1");
            line.Append(CultureInfo.InvariantCulture, $" request={Short(request)} session={Short(session)} cli={cli ?? "-"}");
            line.Append(CultureInfo.InvariantCulture, $" fields={fields} shape={shape} reads={reads} rereads={rereads} steady={(steady ? "yes" : "no")} retries={retries}");
            line.Append(CultureInfo.InvariantCulture, $" check={check} taken={taken}/{fields}");
            line.Append(CultureInfo.InvariantCulture, $" stages={(stages.Count == 0 ? "-" : string.Join(',', stages.Select(s => $"{s.Name}:{s.Ms}")))} total={total}");
            line.Append(CultureInfo.InvariantCulture, $" outcome={(result is null ? "failed" : result.Outcome.ToString().ToLowerInvariant())}");
            line.Append(CultureInfo.InvariantCulture, $" resume={resume} resumes={resumes}");
            return line.ToString();
        }
    }

    static string Short(string id) => id.Length > 8 ? id[..8] : id;

    // The version on the transcript's first event (session.start's copilotVersion), read from
    // no more than its first 64 KiB; null when there is none or it is not a plain version.
    public static string? CliOf(string transcript)
    {
        try
        {
            using var file = new FileStream(transcript, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[64 * 1024];
            var length = file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            var end = Array.IndexOf(buffer, (byte)'\n', 0, length);
            using var first = JsonDocument.Parse(buffer.AsMemory(0, end < 0 ? length : end));
            return first.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("copilotVersion", out var v) && v.ValueKind == JsonValueKind.String
                && v.GetString() is { } version && Plain().IsMatch(version) ? version : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    [GeneratedRegex(@"^[0-9A-Za-z.+-]{1,40}$")]
    private static partial Regex Plain();

    [GeneratedRegex(@"\A[0-9]{1,6}(\.[0-9]{1,6}){1,3}\z")]
    private static partial Regex VersionOnly();
}
