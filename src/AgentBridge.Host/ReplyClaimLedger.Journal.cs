using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Host.Delivery.Staging;

namespace AgentBridge.Host;

// Journal recovery (docs/design/reply-deduplication.md, cut 1b): tail repair and fail-closed compaction.
public sealed partial class ReplyClaimLedger
{
    const int MaxFrameBytes = 8192;
    // Opens a compacted journal. It links to the high-water it replaced, and Claims is the coverage proof: replay holds
    // unless every live claim the snapshot promised follows it, so a cut or partial copy cannot drop one.
    sealed record Snapshot(int V, long Sequence, string Previous, int Claims);

    // Null only for a frame cut short by EOF; a whole frame that fails its length bound or tag is corruption.
    byte[]? ReadFrame(FileStream stream)
    {
        Span<byte> head = stackalloc byte[4];
        if (stream.Length - stream.Position < head.Length) { return null; }
        stream.ReadExactly(head);
        var length = BinaryPrimitives.ReadInt32LittleEndian(head);
        if (length is < 1 or > MaxFrameBytes) { throw new InvalidDataException("frame length"); }
        if (stream.Length - stream.Position < length + 32L) { return null; }
        var bytes = new byte[length]; stream.ReadExactly(bytes);
        var tag = new byte[32]; stream.ReadExactly(tag);
        if (!CryptographicOperations.FixedTimeEquals(tag, FrameTag(bytes))) { throw new InvalidDataException("frame authentication"); }
        return bytes;
    }

    void WriteFrame(Stream stream, byte[] bytes)
    {
        Span<byte> head = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(head, bytes.Length);
        stream.Write(head); stream.Write(bytes); stream.Write(FrameTag(bytes));
    }

    static bool IsSnapshot(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("claims", out _);
    }

    Replay Compacted(Replay state)
    {
        var live = state.Rows.Values.Where(Live).ToList();
        var rowFrames = state.Frames - (state.HasSnapshot ? 1 : 0);
        // Expiry/reacquire can append two frames; pressure must reclaim superseded rows even at a 1:1 dead/live ratio.
        var pressure = state.Length > maxBytes - 2L * (MaxFrameBytes + 36);
        return state.Length < compactBytes || rowFrames <= live.Count
            || (rowFrames - live.Count <= live.Count && !pressure) ? state : Compact(state, live);
    }

    // Never truncates the live journal: a crash before the replace leaves it whole, and one after leaves a snapshot
    // whose link to the unchanged marker proves it, so replay adopts it and advances the marker.
    Replay Compact(Replay state, List<Row> live)
    {
        string temp = path + ".compact", backup = path + ".bak";
        File.Delete(temp); File.Delete(backup); // left by an interrupted compaction; the journal they came from still holds every claim
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Snapshot(1, state.Tip.Sequence + 1, state.Tip.Hash, live.Count), Json);
        using (var stream = PrivateFolder.CreateNew(temp))
        {
            if (OperatingSystem.IsWindows()) { AgentAuditLog.NarrowFileWindows(temp); }
            WriteFrame(stream, bytes);
            var (sequence, previous) = (state.Tip.Sequence + 1, Hash(bytes));
            foreach (var row in live)
            {
                bytes = JsonSerializer.SerializeToUtf8Bytes(row with { Sequence = ++sequence, Previous = previous }, Json);
                WriteFrame(stream, bytes); previous = Hash(bytes);
            }
            stream.Flush(true);
        }
        if (new FileInfo(temp).Length >= state.Length)
        {
            File.Delete(temp); log("reply claim journal compaction skipped (not smaller)"); return state;
        }
        _ = Load(state.Tip, temp); // the replacement must prove the current high-water before it can take over
        replace(temp, path, backup); sync(folder);
        var compacted = Load(state.Tip); // verifies the replacement, then advances the marker past the snapshot
        File.Delete(backup);
        log("reply claim journal compacted");
        return compacted;
    }
}
