using System.Text.Json;

namespace AgentBridge.App.Core;

// The named objects of a profile's window hand-over (#8404), beside its single-instance lock
// (Local\<name>): the next window's own lock, so one take-over runs at a time, and its "ready"
// signal to the old window. The main lock is the single-instance one, owned by the app.
public sealed class NamedHandoverSignals(string name, Mutex main) : IHandoverSignals, IDisposable
{
    readonly EventWaitHandle ready = new(false, EventResetMode.AutoReset, ReadyName(name));
    Mutex? next = null;

    public static string ReadyName(string name) => $@"Local\{name}.ready";

    public bool ClaimNext() => next is null && main is null;

    public void SayReady() { }

    public bool TakeMain(TimeSpan wait) => false;

    public void Dispose()
    {
        next?.Dispose();
        ready.Dispose();
    }
}

public sealed record WindowView(bool Shown)
{
    public void Save(string path) { }

    public static WindowView? Take(string path) => null;
}
