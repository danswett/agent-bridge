namespace AgentBridge.Host.Delivery;

#if INJECTOR
internal
#else
public
#endif
enum SubmitKey { None, Enter, Queue, Tab, Clear }

internal static class SubmitKeys
{
    public const string Protocol = "agent-bridge-keys 4";

    public static bool TryDecode(string value, out SubmitKey key)
    {
        key = value switch { "1" => SubmitKey.Enter, "2" => SubmitKey.Queue, "3" => SubmitKey.Tab, "4" => SubmitKey.Clear, _ => SubmitKey.None };
        return value is "0" or "1" or "2" or "3" or "4";
    }
}
