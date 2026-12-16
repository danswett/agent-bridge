import Foundation

/// Receives every envelope in wire order, including subscription responses.
public struct SessionStore: Sendable {
    public private(set) var sessions: [String: BridgeSession] = [:]
    public private(set) var lastSequence: Int?
    public private(set) var isSynchronized = false
    public private(set) var discoveryHold: String?
    private var order: [String] = []
    private var snapshot: [String: BridgeSession]?
    private var snapshotOrder: [String] = []
    private var subscriptionID: Int?
    private var waitingForSnapshot = true

    public init() {}

    public mutating func expectSubscription(_ requestID: Int) {
        subscriptionID = requestID
        isSynchronized = false
    }

    /// Returns false if a sequence gap or invalid snapshot requires resubscription.
    @discardableResult
    public mutating func receive(_ envelope: BridgeEnvelope) -> Bool {
        if let id = envelope.re, id == subscriptionID {
            subscriptionID = nil
            if envelope.ok == true {
                snapshot = [:]
                snapshotOrder = []
                waitingForSnapshot = false
            }
            return true
        }
        guard envelope.ev != nil else { return true }
        if let seq = envelope.seq {
            let contiguous = lastSequence.map { $0 < Int.max && seq == $0 + 1 } ?? true
            lastSequence = seq
            if !contiguous {
                return discardSnapshot()
            }
        }
        guard !waitingForSnapshot else { return true }
        switch envelope.ev {
        case "session.upsert":
            guard let data = envelope.data, let session = BridgeSession(json: data) else { return true }
            if snapshot != nil {
                if snapshot?[session.id] == nil {
                    snapshotOrder.append(session.id)
                }
                snapshot?[session.id] = session
            } else {
                if sessions[session.id] == nil {
                    order.append(session.id)
                }
                sessions[session.id] = session
            }
        case "session.remove":
            guard let id = envelope.data?["id"]?.string else { return true }
            if snapshot != nil {
                snapshot?.removeValue(forKey: id)
                snapshotOrder.removeAll { $0 == id }
            } else {
                sessions.removeValue(forKey: id)
                order.removeAll { $0 == id }
            }
        case "sessions.synced":
            guard let snapshot else { return true }
            guard let data = envelope.data, Self.validDiscovery(data),
                  data.validIfPresent("live", { $0.array?.allSatisfy { $0.string != nil } == true }),
                  data.validIfPresent("handles", Self.validHandles) else { return discardSnapshot() }
            // Updates and refreshes preserve the person's place in the list.
            order = order.filter { snapshot[$0] != nil } + snapshotOrder.filter { !order.contains($0) }
            sessions = snapshot
            self.snapshot = nil
            snapshotOrder = []
            isSynchronized = true
            discoveryHold = data["discoveryHeld"]?["reason"]?.string
        case "discovery.changed":
            guard let data = envelope.data, Self.validDiscovery(data) else { return true }
            discoveryHold = data["discoveryHeld"]?["reason"]?.string
        default:
            break
        }
        return true
    }

    /// A later event cannot repair a partial list. Keep the last complete
    /// snapshot and its discovery hold until a new subscription succeeds.
    private mutating func discardSnapshot() -> Bool {
        snapshot = nil
        snapshotOrder = []
        isSynchronized = false
        let needsRequest = !waitingForSnapshot && subscriptionID == nil
        waitingForSnapshot = true
        return !needsRequest
    }

    private static func validDiscovery(_ data: JSONValue) -> Bool {
        guard case .object = data else { return false }
        return data.validIfPresent("discoveryHeld") { hold in
            hold["reason"]?.string != nil && hold["agents"]?.array?.allSatisfy { $0.string != nil } == true
        }
    }

    private static func validHandles(_ value: JSONValue) -> Bool {
        guard case let .object(handles) = value else { return false }
        return handles.values.allSatisfy { $0.protocolInteger != nil }
    }

    public var orderedSessions: [BridgeSession] {
        order.compactMap { sessions[$0] }
    }
}
