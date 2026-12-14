using AgentBridge.Host.Delivery;

namespace AgentBridge.Host;

// L5 activation (session-adoption.md section 9, inbox-contract §6): the one place every typing route meets, the console injector, refuses
// an inbox-owned session's process. Replies, answers, clear-and-send, the doorbell, the deaf watch, /exit and launch sizing all type or
// read through an IConsoleInjector, so none of them can act on a session whose persisted inputOwner is inbox, whether or not that route
// checks ownership itself. Nothing is typed, read or resized there: a key plan is NothingTyped, a screen read and a resize have a problem.
// - The process is matched to its sessions by discovery (`sessionsOf`); a process any inbox-owned session holds is refused, so a stale or
//   doubled binding refuses rather than types. A headless runtime discovery has not bound yet has no console to attach to.
// - Ownership that cannot be read is inbox (InboxInputOwnership), so an unreadable gate refuses too. Refusals are logged once per
//   process, not per read: the lane's screen reads repeat.
internal sealed class InboxOwnedConsoleFence(IConsoleInjector inner, Func<int, IEnumerable<string>> sessionsOf, IInputOwnership owners,
    Action<string> log) : IConsoleInjector
{
    internal const string Refusal = "this session's input is its inbox (inputOwner = inbox); nothing is typed or read from its console";
    static readonly InjectionResult Untyped = new(InjectionStatus.NothingTyped, Refusal) { EnterWritten = false, SubmitWritten = false };
    readonly HashSet<int> said = [];

    // Checked again once the worker holds the typing slot (an injection can wait there behind another), after the caller's own checks, and
    // with the caller's Final when it has one, at each key; a plan without a Final is not given one, so a legacy delivery's worker is unchanged.
    // Reads and resizes, which type nothing, are checked once, before the slot.
    public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
    {
        if (Owned(processId)) { return Task.FromResult(Untyped); }
        var proceed = plan.Proceed;
        var final = plan.Final;
        var rechecked = final is null
            ? plan with { Proceed = () => proceed?.Invoke() ?? (Owned(processId) ? Refusal : null) }
            : plan with { Proceed = () => proceed?.Invoke() ?? (Owned(processId) ? Refusal : null), Final = () => final() ?? (Owned(processId) ? Refusal : null) };
        return inner.InjectAsync(processId, rechecked, cancellationToken);
    }

    public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default) =>
        Owned(processId) ? Task.FromResult(new ConsoleScreen(null, Refusal)) : inner.ReadScreenAsync(processId, cancellationToken);

    public Task<ConsoleWidth> WidenAsync(int processId, DateTimeOffset createdAt, int columns, CancellationToken cancellationToken = default) =>
        Owned(processId) ? Task.FromResult(new ConsoleWidth(null, Refusal, false)) : inner.WidenAsync(processId, createdAt, columns, cancellationToken);

    public Task<ConsoleWidth> SizeForLaunchAsync(int processId, DateTimeOffset createdAt, int columns, CancellationToken cancellationToken = default) =>
        Owned(processId) ? Task.FromResult(new ConsoleWidth(null, Refusal, false)) : inner.SizeForLaunchAsync(processId, createdAt, columns, cancellationToken);

    bool Owned(int processId)
    {
        string? owned;
        try { owned = sessionsOf(processId).FirstOrDefault(owners.InboxOwns); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Which session holds the process is unknown, so it may be an inbox-owned one: refuse, as an unreadable gate does.
            lock (said) { if (said.Add(processId)) { log($"console of pid {processId} refused: its sessions could not be read ({error.GetType().Name})"); } }
            return true;
        }
        lock (said)
        {
            if (owned is null) { said.Remove(processId); return false; }
            if (said.Add(processId)) { log($"console of pid {processId} refused: {owned[..Math.Min(8, owned.Length)]} is inbox-owned"); }
        }
        return true;
    }
}
