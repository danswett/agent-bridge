namespace AgentBridge.Host.Core.Transcripts;

internal enum TranscriptReadKind { ColdReplay, ResetReplay, Append }

// Byte interval includes the newline. ReadEpoch is process-local, NOT a durable lineage
// witness or a wire generation; even a complete cold replay has unknown lineage.
internal sealed record TranscriptRecord(Guid ReadEpoch, long Start, long End, TranscriptReadKind Kind, bool CompletePrefix);

internal sealed record MainTextPublication(string Text, TranscriptRecord? Record);
