using System.Collections.Concurrent;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery.Codex;

// #7947: a Codex question the transcript does not show. Asked through Codex's code-mode tool, the question is written to
// the rollout only as JavaScript source (seen live, Dec 16, on a session reporting cli 0.178.0), and the host does not read
// that. So while such a call is begun and not returned, the session's screen is read, and a prompt recognised there
// (CodexQuestionScreen.Seen) is shown as a question to answer at the machine. Nothing is ever typed on this reading.
public sealed class CodexScreenQuestions(SessionSource source, IConsoleInjector injector, TimeProvider? time = null, Action<string>? log = null)
{
    public const string IdPrefix = "codex-screen:";
    readonly ConcurrentDictionary<string, Question> seen = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, byte> watching = new(StringComparer.Ordinal);
    readonly TimeProvider time = time ?? TimeProvider.System;

    // A look is a console attach, and in code mode every tool Codex runs is such a call. So the first look waits until the
    // call has been out this long, and each look after it waits twice as long as the last, up to Slowest. A question waits
    // for a person; a few seconds late is nothing to them.
    public TimeSpan First { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan Slowest { get; init; } = TimeSpan.FromSeconds(24);

    public Question? Get(string id) => seen.GetValueOrDefault(id);

    // For SessionSource.Changed: a Codex session that changed is watched until no code-mode call is out. One watch a session.
    public Task NoteSessionAsync(Session session)
    {
        if (session.Agent != AgentKind.Codex) { return Task.CompletedTask; }
        // A question held for a call that has since returned goes at once, not at the watch's next look.
        if (seen.TryGetValue(session.Id, out var held) && IdPrefix + Pending(session.Id) != held.Id) { return ClearAsync(session.Id); }
        return session.ProcessId is null || !watching.TryAdd(session.Id, 0) ? Task.CompletedTask : WatchAsync(session.Id);
    }

    string? Pending(string id) => source.Files(id)?.Transcript is { Length: > 0 } rollout ? CodexQuestionRollout.PendingCode(rollout) : null;

    async Task ClearAsync(string id)
    {
        if (seen.TryRemove(id, out _)) { await source.ScreenQuestionChangedAsync(id); }
    }

    async Task WatchAsync(string id)
    {
        try
        {
            for (var wait = First; Pending(id) is not null; wait = wait + wait > Slowest ? Slowest : wait + wait)
            {
                await Task.Delay(wait, time);
                if (!await LookAsync(id)) { return; }
            }
            await ClearAsync(id);
        }
        catch (Exception e) { log?.Invoke($"codex screen question watch for {id} stopped: {e.GetType().Name}: {e.Message}"); }
        finally { watching.TryRemove(id, out _); }
    }

    // One look. True while a code-mode call is out, so there is reason to look again.
    public async Task<bool> LookAsync(string id)
    {
        var pending = Pending(id);
        Question? now = null;
        if (pending is not null && source.GetUnbudgeted(id)?.ProcessId is { } pid)
        {
            IReadOnlyList<string>? rows = null;
            try { rows = (await injector.ReadScreenAsync(pid)).Rows; }
            catch (Exception e) when (e is not OperationCanceledException) { }
            if (rows is not null && CodexQuestionScreen.Seen(rows) is { } prompt)
            {
                var asked = IdPrefix + pending;
                now = seen.TryGetValue(id, out var held) && held.Id == asked && held.Message == prompt.Text && held.Fields[0].Options!.Select(o => o.Value).SequenceEqual(prompt.Labels) ? held
                    : new Question
                    {
                        Id = asked, Kind = QuestionKind.Form, Message = prompt.Text, AskedAt = time.GetUtcNow(), AnswerAtMachine = true,
                        Fields = [new Field { Name = "answer", Type = FieldType.Choice, Options = [.. prompt.Labels.Select(l => new Option(l))], Required = true }],
                    };
            }
        }
        var before = seen.GetValueOrDefault(id);
        if (now is null) { seen.TryRemove(id, out _); } else { seen[id] = now; }
        if (!ReferenceEquals(before, now)) { await source.ScreenQuestionChangedAsync(id); }
        return pending is not null;
    }
}
