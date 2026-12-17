using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// #7041 A3 (docs/design/ha-gate-counters.md, section 4): the person forgives a stream's known gap, a torn tail or a head
// that missed its last write, so the audit reads complete again from here. The acknowledgement row records what the head
// expected and what was found, MACed with the device key; the head keeps the forgiven gate sequence, so readers count runs
// at or below it as an acknowledged gap rather than a sequence break. A coverage break (a lost root, a changed prefix) is
// never forgiven.
public sealed partial class AgentAuditLog
{
    internal const string AcknowledgeAction = "audit.acknowledge";
    const string AcknowledgeDomain = "agent-bridge audit acknowledge v1";

    sealed record Acknowledgement(string Fault, string Request, string? ExpectedTail, long ExpectedLength, string? ExpectedSha256,
        long ExpectedSequence, string FoundTail, long FoundLength, string FoundSha256, bool FoundTorn, long Through, string Mac);

    // The person's acknowledgement, from the app alone (host.audit.acknowledge): the streams it forgave.
    public IReadOnlyList<string> Acknowledge()
    {
        if (DeviceKey is null) { throw new InvalidOperationException("acknowledging the audit needs the device key"); }
        var forgiven = new List<string>();
        foreach (var launch in new[] { false, true })
        {
            if (Continuity(profile, launch, log) != "audit-incomplete") { continue; }
            var stream = launch ? "launches" : "agents";
            if (!AppendCore(new AgentAuditEntry("local", Guid.NewGuid().ToString(), "person:app", [], AcknowledgeAction, stream, "acknowledged"),
                acknowledge: true))
            { throw new IOException($"the {stream} audit acknowledgement was not written"); }
            forgiven.Add(stream);
        }
        return forgiven.Count > 0 ? forgiven
            : throw new InvalidOperationException("the audit has no gap to acknowledge; a coverage break cannot be acknowledged");
    }

    // Under the folder lock, before the row is written: what the head expected, what is there, and the sequence forgiven.
    Acknowledgement Acknowledging(string folder, bool launch, Head? expected, string fault, string request)
    {
        if (fault != "audit-incomplete" || DeviceKey is null || !VerifyProfile(profile, launch, log, chainOnly: true).Intact)
        { throw new IOException("only an audit-incomplete gap over an intact chain can be acknowledged"); }
        var found = CaptureHead(folder, launch, expected?.RetiringRoot);
        var through = new[] { LastGateSequence(folder, false), LastGateSequence(folder, true),
            ReadHead(folder, false)?.Sequence ?? 0, ReadHead(folder, true)?.Sequence ?? 0 }.Max();
        var value = new Acknowledgement(fault, request, expected?.Tail, expected?.Length ?? 0, expected?.TailSha256, expected?.Sequence ?? 0,
            found.Tail, found.Length, found.TailSha256, EndsWithoutNewline(Path.Combine(folder, found.Tail)), through, "");
        return value with { Mac = AcknowledgementMac(value, DeviceKey) };
    }

    static string AcknowledgementMac(Acknowledgement value, P256KeyPair key) =>
        Convert.ToHexString(DeviceMacFile.Mac(JsonSerializer.SerializeToUtf8Bytes(value with { Mac = "" }, Json), key,
            Encoding.UTF8.GetBytes(AcknowledgeDomain)));

    static bool AcknowledgementValid(Acknowledgement value, P256KeyPair key, JsonElement row) =>
        value.Mac is { Length: 64 } && row.TryGetProperty("request", out var request) && request.ValueKind == JsonValueKind.String
        && request.GetString() == value.Request
        && row.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.String && action.GetString() == AcknowledgeAction
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(AcknowledgementMac(value, key)), Encoding.ASCII.GetBytes(value.Mac));

    // The newest acknowledgement a stream's head names; read inside a reader's snapshot.
    internal static (string? Request, long Through, DateTimeOffset? At) Acknowledged(string folder, bool launch) =>
        ReadHead(folder, launch) is { } head ? (head.AcknowledgedRequest, head.AcknowledgedThrough, head.AcknowledgedAt) : (null, 0, null);
}
