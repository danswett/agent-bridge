using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;

namespace AgentBridge.Hooks;

// #1003 C2 (docs/design/claude-approval-channel.md): Claude's PermissionRequest hook asks the host's approval.wait. Before anything is sent, the
// credential above all, the pipe's server must run the image the hook pointer names, as this user, at this elevation, so a same-user squatter
// on the pipe name cannot hand it an allow. Only an exact "allow" or "deny" is a verdict; anything else prints nothing, so Claude asks at the
// machine. Not stopped (the design note says so): a same-user process that can rewrite the pointer or replace the host image it names.
public static class ClaudeApprovalClient
{
    public const string Op = "approval.wait";
    // Over the host's 100 s wait and under the 120 s Claude gives the hook, so the hook ends itself, with no output, if the host never replies.
    public static readonly TimeSpan Wait = ClaudeApproval.Wait + TimeSpan.FromSeconds(10);
    public const int MaxEvent = 16 * 1024;
    const int MaxFrame = 65_519;

    // Claude's decision for a verdict: allow or deny, else nothing.
    public static string Reply(string? verdict) => verdict switch
    {
        "allow" => "{\"hookSpecificOutput\":{\"hookEventName\":\"PermissionRequest\",\"decision\":{\"behavior\":\"allow\"}}}\n",
        "deny" => "{\"hookSpecificOutput\":{\"hookEventName\":\"PermissionRequest\",\"decision\":{\"behavior\":\"deny\",\"message\":\"Denied from a Slipgates device.\"}}}\n",
        _ => "",
    };

    // Connects to the pipe, proves its server is the host, then asks. Null for no verdict; log hears one word why.
    [SupportedOSPlatform("windows")]
    public static async Task<string?> AskAsync(string pipeName, string hostImage, string token, string eventJson, Action<string> log, CancellationToken ct = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Wait);
        // Not CurrentUserOnly: it compares the pipe's owner with this token's owner, which is Administrators when elevated, so the same user
        // elevated was shut out (#9085, as LocalClient). ServerRefusal proves the server's image, user and elevation instead. Identification:
        // the server may not act with this token.
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
        try
        {
            await pipe.ConnectAsync(TimeSpan.FromSeconds(2), deadline.Token);
            if (ServerRefusal(pipe, hostImage) is { } why) { log("server-" + why); return null; }
            return await AskAsync(pipe, token, eventJson, log, deadline.Token);
        }
        catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
        {
            log(e is OperationCanceledException or TimeoutException ? "unreachable" : "pipe");
            return null;
        }
    }

    // The conversation alone, on a stream whose server has been proven: hello, agent.hello with the session's credential, then approval.wait.
    public static async Task<string?> AskAsync(Stream pipe, string token, string eventJson, Action<string> log, CancellationToken ct)
    {
        using (var hello = await CallAsync(pipe, 1, "hello", null, null, ct)) { if (Result(hello) is null) { log("hello"); return null; } }
        using (var agent = await CallAsync(pipe, 2, "agent.hello", "token", token, ct)) { if (Result(agent) is null) { log("agent-hello"); return null; } }
        using var reply = await CallAsync(pipe, 3, Op, "event", eventJson, ct);
        if (Result(reply) is not { ValueKind: JsonValueKind.Object } result) { log("refused"); return null; }
        var verdict = result.TryGetProperty("verdict", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (verdict is "allow" or "deny") { return verdict; }
        log(result.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String && r.GetString() is { Length: > 0 and <= 16 } why && why.All(c => char.IsAsciiLetterLower(c) || c == '-') ? why : "none");
        return null;
    }

    static JsonElement? Result(JsonDocument? response) =>
        response?.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True
            ? root.TryGetProperty("result", out var result) ? result : default(JsonElement) : null;

    // Sends one request and reads frames until its response, passing over events and progress. Null when the pipe ends first.
    static async Task<JsonDocument?> CallAsync(Stream pipe, int id, string op, string? field, string? value, CancellationToken ct)
    {
        using var body = new MemoryStream();
        using (var writer = new Utf8JsonWriter(body, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("id", id);
            writer.WriteString("op", op);
            writer.WriteStartObject("data");
            if (field is not null) { writer.WritePropertyName(field); writer.WriteRawValue(Literal(value ?? ""), skipInputValidation: true); }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        if (body.Length > MaxFrame) { return null; }
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)body.Length);
        body.GetBuffer().AsSpan(0, (int)body.Length).CopyTo(frame.AsSpan(4));
        await pipe.WriteAsync(frame, ct);
        await pipe.FlushAsync(ct);
        while (true)
        {
            var header = new byte[4];
            if (!await FillAsync(pipe, header, ct)) { return null; }
            var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
            if (length > MaxFrame) { return null; }
            var bytes = new byte[length];
            if (!await FillAsync(pipe, bytes, ct)) { return null; }
            JsonDocument doc;
            try { doc = JsonDocument.Parse(bytes); }
            catch (JsonException) { return null; }
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("re", out var re) && re.ValueKind == JsonValueKind.Number
                && re.TryGetInt32(out var answered) && answered == id && root.TryGetProperty("ok", out _)) { return doc; }
            doc.Dispose();
        }
    }

    // A JSON string literal in raw UTF-8, escaping only what JSON requires, so an event under MaxEvent chars is at most 3 bytes a char and fits
    // MaxFrame (the encoder writes an emoji as two 6-byte escapes). A lone surrogate becomes U+FFFD. Only control characters, which a JSON event
    // carries escaped, grow past 3 bytes; a frame they overflow is no verdict, so Claude asks at the machine.
    static byte[] Literal(string value)
    {
        var text = new StringBuilder(value.Length + 2).Append('"');
        foreach (var c in value)
        {
            _ = c switch
            {
                '"' => text.Append("\\\""),
                '\\' => text.Append("\\\\"),
                '\n' => text.Append("\\n"),
                '\r' => text.Append("\\r"),
                '\t' => text.Append("\\t"),
                < ' ' => text.Append("\\u").Append(((int)c).ToString("x4")),
                _ => text.Append(c),
            };
        }
        return Encoding.UTF8.GetBytes(text.Append('"').ToString());
    }

    static async Task<bool> FillAsync(Stream pipe, byte[] buffer, CancellationToken ct)
    {
        for (var at = 0; at < buffer.Length;)
        {
            var n = await pipe.ReadAsync(buffer.AsMemory(at), ct);
            if (n == 0) { return false; }
            at += n;
        }
        return true;
    }

    // Null when the process serving the pipe runs hostImage as this user at this elevation; otherwise one word why. Fails closed.
    [SupportedOSPlatform("windows")]
    internal static string? ServerRefusal(NamedPipeClientStream pipe, string hostImage)
    {
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid)) { return "process"; }
        var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero) { return "process"; }
        try
        {
            var image = new char[32768];
            var size = image.Length;
            if (!QueryFullProcessImageNameW(process, 0, image, ref size)) { return "image"; }
            if (!Path.IsPathFullyQualified(hostImage)
                || !string.Equals(Path.GetFullPath(new string(image, 0, size)), Path.GetFullPath(hostImage), StringComparison.OrdinalIgnoreCase)) { return "image"; }
            if (!OpenProcessToken(process, TokenQuery, out var token)) { return "owner"; }
            try
            {
                using var server = new WindowsIdentity(token);
                using var self = WindowsIdentity.GetCurrent();
                if (server.User is null || server.User != self.User) { return "owner"; }
                var elevated = Elevated(token);
                if (elevated is null || elevated != Elevated(self.AccessToken.DangerousGetHandle())) { return "elevation"; }
                return null;
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    static bool? Elevated(IntPtr token)
    {
        var buffer = Marshal.AllocHGlobal(sizeof(int));
        try { return GetTokenInformation(token, TokenElevation, buffer, sizeof(int), out _) ? Marshal.ReadInt32(buffer) != 0 : null; }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    const uint ProcessQueryLimitedInformation = 0x1000;
    const uint TokenQuery = 0x0008;
    const int TokenElevation = 20;
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageNameW(IntPtr process, int flags, [Out] char[] name, ref int size);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returned);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr handle);
}
