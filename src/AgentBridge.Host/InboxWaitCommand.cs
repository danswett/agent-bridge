using System.Text.Json;

namespace AgentBridge.Host;

public static class InboxWaitCommand
{
    public const int TimedOut = 32;

    internal static Task<int> ExecuteAsync(IReadOnlyList<string> args, TextWriter output, TextWriter error,
        Func<object, Task<JsonElement>> unread, TimeProvider time, Func<TimeSpan, Task> delay) => throw new NotImplementedException();
}
