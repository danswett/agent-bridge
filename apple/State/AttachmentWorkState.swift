enum AttachmentWorkState {
    case idle, uploading, cancelling, removing

    var busy: Bool { self != .idle }
    var canCancel: Bool { self == .uploading }

    /// Keep the composer locked until the original endpoint has settled and cleaned up.
    mutating func requestCancellation() -> Bool {
        guard canCancel else { return false }
        self = .cancelling
        return true
    }
}
