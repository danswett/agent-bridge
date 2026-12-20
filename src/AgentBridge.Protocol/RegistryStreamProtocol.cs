using System.Text.Json;

namespace AgentBridge.Protocol;

// The negotiated registry limits (docs/protocol/roster.md, "Negotiated registry caps"). A relay
// advertises its record and frame caps in ready; a reader advertises its frame cap in hello. A peer
// that advertises nothing keeps the legacy bounds: 16 KiB records and the 65,561-byte frame.
public static class RegistryStreamProtocol
{
    public const string RelayCapability = "registryStreamV1";
    public const string MetadataCapability = "rosterMetadataV1";
    // The relay admits signed page sets (page/pages) and shows a machine's set only whole, at one revision.
    public const string PagesCapability = "registryPagesV1";
    // The relay keeps a set's signed legacy companion and serves it to readers that cannot take the set (dual view, #6394).
    // A host pages only with both: an older relay refuses the companion as a conflict.
    public const string DualViewCapability = "registryDualViewV1";
    // The relay admits shard sets, pairs each with the host's signed legacy companion put just before it, and serves that
    // companion to readers without registry.shards. A host publishes shards only with it.
    public const string ShardsCapability = "registryShardsV1";
    public const string DisplayRoleCapability = "rosterMetadataDisplayRoleV1";
    // The name and lifecycle metadata groups (#4969 R2), advertised and admitted since R2h like those below. No producer emits them before #8996.
    public const string NameCapability = "rosterMetadataNameV1";
    public const string LifecycleCapability = "rosterMetadataLifecycleV1";
    // ...and the launch and assignment groups (#4969 R2c).
    public const string LaunchCapability = "rosterMetadataLaunchV1";
    public const string AssignmentCapability = "rosterMetadataAssignmentV1";
    // ...and the queue and usage groups (#4969 R2d).
    public const string QueueCapability = "rosterMetadataQueueV1";
    public const string UsageCapability = "rosterMetadataUsageV1";
    // ...and record-level machineMetadata: identity, load, connectivity and counts (#4969 R2e).
    public const string MachineCapability = "rosterMetadataMachineV1";
    // #8996 N2: the relay serves a record whole only to a reader that advertised every metadata group it carries, else its base.
    public const string MetadataProjectionCapability = "rosterMetadataProjectionV1";
    public const int LegacyMaxRecordBytes = 16 * 1024;
    public const int MaxRecordBytes = 96 * 1024;
    public const int MaxFrameBytes = 128 * 1024;
    // One registry read's budget at the reader: frames, the terminal one included, and their UTF-8 bytes (#6394).
    public const int MaxReadFrames = 256;
    public const int MaxReadBytes = 8 * 1024 * 1024;
    // A legacy reader's read or stream is refused with this, never sent a trimmed or oversized reply.
    public const string UpdateNeeded = "too-large-for-client-update-needed";

    // Absent, malformed or below the legacy bound reads as no advert; a peer never raises our own ceiling.
    public static int ReadCap(JsonElement message, string field, int legacy, int ceiling) =>
        Cap(message, field) is int n && n >= legacy ? Math.Min(n, ceiling) : legacy;

    // The signed-record budget for this connection, from the relay's ready: its advertised record cap
    // clamped to ours, or exactly 16 KiB unless it advertises a valid record and frame cap.
    // R2 uses the same budget to select enrichment.
    public static int RecordBudget(JsonElement ready) =>
        Cap(ready, "maxFrameBytes") > LegacyMaxRecordBytes ? ReadCap(ready, "maxRecordBytes", LegacyMaxRecordBytes, MaxRecordBytes) : LegacyMaxRecordBytes;

    static int? Cap(JsonElement message, string field) =>
        message.ValueKind == JsonValueKind.Object && message.TryGetProperty("registry", out var caps) && caps.ValueKind == JsonValueKind.Object
        && caps.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : null;
}
