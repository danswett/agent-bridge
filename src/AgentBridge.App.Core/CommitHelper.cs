using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.App.Core;

// U4 N4c of #6367 (no-restart-update-architecture.md section 5 steps 1-2): the isolated committer helper's one run. The
// requester started it with its ask (transaction, generation, old generation, next slot) and asked the root observer to
// admit it (UpdateRequest); it waits until the observer's durable intent names it, then, under the package lock and
// inside its nonrenewable writer deadline, persists its baseline handoff with the pair serving now (InstallProcesses), and
// commits (UpdateCommitter) with the root observer's acknowledgment of the published record (UpdateAcknowledgment). The
// observer completes the switch from there. Effect fencing and write quiescing are U5's; the old host writes its session
// baseline as it leaves (host.restart's switch). Null when committed; otherwise why not. No caller yet.
public sealed class CommitHelper(string root, InstallProcesses install, TimeProvider? time = null)
{
    public sealed record Ask(string Transaction, long Generation, long? OldGeneration, SlotPointer.Target Next);

    readonly TimeProvider time = time ?? TimeProvider.System;
    public TimeSpan AdmissionWait { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(100);

    static readonly JsonSerializerOptions Json = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true };

    // The ask as the requester passes it on the helper's command line: base64url JSON, read strictly (its slot too).
    public static string Encode(Ask ask) => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(ask, Json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static Ask? Decode(string encoded)
    {
        try
        {
            var text = encoded.Replace('-', '+').Replace('_', '/');
            var bytes = Convert.FromBase64String(text.PadRight(text.Length + (4 - text.Length % 4) % 4, '='));
            if (JsonSerializer.Deserialize<Ask>(bytes, Json) is not { Transaction.Length: > 0, Generation: > 0, Next: { } next } ask) { return null; }
            SlotPointer.CheckReference(next);
            return ask;
        }
        catch (Exception e) when (e is FormatException or JsonException or InvalidDataException) { return null; }
    }

    public async Task<string?> RunAsync(Ask ask, UpdateObserver.Identity self, Func<UpdateTransaction.Record, UpdateObserver.Identity?>? acknowledge = null,
        CancellationToken ct = default)
    {
        var intents = new WriterIntent(root, time);
        var until = time.GetUtcNow() + AdmissionWait;
        // Admitted once the observer's durable intent names this helper, this transaction and generation.
        while (intents.AdmitLock(self.Pid, self.Started, ask.Transaction, ask.Generation) is { } waiting)
        {
            if (time.GetUtcNow() >= until) { return $"not-admitted: {waiting}"; }
            await Task.Delay(Poll, time, ct).ConfigureAwait(false);
        }
        WriterIntent.Record intent;
        string active;
        try
        {
            intent = intents.Read() ?? throw new InvalidDataException("no-writer-intent");
            // Strict pointer metadata only: the committer verifies the payload under its lock, so the helper spends none
            // of its writer budget pinning or hashing the active slot.
            active = new SlotPointer(root).Targets() is [var current, ..] ? current.Slot.RelativePath : "current";
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException) { return $"unreadable: {e.Message}"; }
        // The pair serving now is the one the switch replaces; without it there is nothing to hand off from.
        if (install.PairIn(active) is not { } oldPair) { return "no-old-pair"; }
        try
        {
            var left = intent.WriterDeadline - time.GetUtcNow();
            if (left <= TimeSpan.Zero) { return "writer-deadline-passed"; }
            using var held = intents.Lock(left);
            if (held is null) { return "package-lock-timeout"; }
            new BaselineHandoff(root, time).Persist(held, intent, self.Pid, self.Started, oldPair);
        }
        catch (InvalidOperationException e) { return e.Message; }
        return new UpdateCommitter(root, time).Commit(new(self.Pid, self.Started, ask.Transaction, ask.Generation, ask.OldGeneration, ask.Next),
            acknowledge ?? (record => new UpdateAcknowledgment(root, time).WaitAsync(record, intent.WriterDeadline, Poll).GetAwaiter().GetResult()));
    }
}
