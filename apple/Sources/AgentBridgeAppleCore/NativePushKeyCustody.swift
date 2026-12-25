import CryptoKit
import Foundation

/// Named-blob storage for push key custody. A7b adds the Keychain-backed store.
/// Implementations must not call back into `NativePushKeyCustody`: a nested mutation throws `.store`.
public protocol PushKeyStore: Sendable {
    func load(_ name: String) throws -> Data?
    func save(_ data: Data, name: String) throws
    func remove(_ name: String) throws
    func names(prefix: String) throws -> [String]
}

public final class InMemoryPushKeyStore: PushKeyStore, @unchecked Sendable {
    private let lock = NSLock()
    private var items: [String: Data] = [:]

    public init() {}

    public func load(_ name: String) throws -> Data? { lock.withLock { items[name] } }
    public func save(_ data: Data, name: String) throws { lock.withLock { items[name] = data } }
    public func remove(_ name: String) throws { _ = lock.withLock { items.removeValue(forKey: name) } }
    public func names(prefix: String) throws -> [String] { lock.withLock { items.keys.filter { $0.hasPrefix(prefix) }.sorted() } }
}

public enum PushKeyCustodyError: Error, CustomStringConvertible, CustomDebugStringConvertible {
    case store, malformed, collision, consent

    public var description: String { "push key custody failed" }
    public var debugDescription: String { description }
}

/// One host-and-account RFC 8291 binding. Descriptions never show key bytes, the keyId or the owner.
public struct PushKeyBinding: Sendable, CustomStringConvertible, CustomDebugStringConvertible, CustomReflectable {
    public let keyId: Data
    public let generation: UInt64
    public let authSecret: Data
    public let privateKey: P256.KeyAgreement.PrivateKey

    /// Uncompressed P-256 point, as RFC 8291 `p256dh` expects.
    public var publicKey: Data { privateKey.publicKey.x963Representation }
    public var description: String { "PushKeyBinding(generation: \(generation), redacted)" }
    public var debugDescription: String { description }
    public var customMirror: Mirror { Mirror(self, children: ["generation": generation]) }
}

/// Custody for the client's push key pair and auth secret. The index `pushbind:<owner>` names the current
/// keyId and generation; a `pushkey:<keyId>` record is usable only while that index points back at it.
/// Every decode, store or consent fault yields no binding.
public struct NativePushKeyCustody: Sendable {
    private static let keyPrefix = "pushkey:"
    private static let indexPrefix = "pushbind:"
    private static let version: UInt8 = 1
    /// Serializes compound operations across every instance in the process, so a check and its publish are atomic.
    private static let lock = NSRecursiveLock()
    /// Thread-local marker for a custody mutation in progress, so a store callback cannot re-enter one.
    private static let activeKey = "AgentBridgeAppleCore.NativePushKeyCustody.active"

    private let store: any PushKeyStore
    private let newKeyId: @Sendable () -> Data

    public init(store: any PushKeyStore, newKeyId: @escaping @Sendable () -> Data = { randomBytes(16) }) {
        self.store = store
        self.newKeyId = newKeyId
    }

    static func keyName(_ keyId: Data) -> String { keyPrefix + hex(keyId) }

    static func indexName(origin: String, accountId: String) -> String {
        indexPrefix + hex(Data(origin.utf8)) + ":" + hex(Data(accountId.utf8))
    }

    /// The consented binding for this account, or nil.
    public func binding(origin: String, accountId: String) -> PushKeyBinding? {
        let name = Self.indexName(origin: origin, accountId: accountId)
        guard let index = try? readIndex(name), index.consent else { return nil }
        return lookup(keyId: index.keyId)
    }

    /// Records consent and returns the existing binding, or creates one.
    public func provision(origin: String, accountId: String) throws -> PushKeyBinding {
        try exclusive {
            if let current = binding(origin: origin, accountId: accountId) { return current }
            return try replace(origin: origin, accountId: accountId, rotating: false)
        }
    }

    /// Issues a new key pair and secret under a higher generation; the old key stops working at once.
    /// Throws unless the binding exists with consent on; only provision grants consent.
    public func rotate(origin: String, accountId: String) throws -> PushKeyBinding {
        try exclusive {
            let name = Self.indexName(origin: origin, accountId: accountId)
            guard try readIndex(name)?.consent == true else { throw PushKeyCustodyError.consent }
            return try replace(origin: origin, accountId: accountId, rotating: true)
        }
    }

    /// Index-gated lookup, used by the extension to pick the decryption key.
    public func lookup(keyId: Data) -> PushKeyBinding? {
        let name = Self.keyName(keyId)
        guard let data = try? store.load(name) else { return nil }
        guard let record = Self.decodeKey(data), record.binding.keyId == keyId else {
            try? store.remove(name)
            return nil
        }
        guard let index = try? readIndex(record.owner), index.consent, index.keyId == keyId,
              index.generation == record.binding.generation else { return nil }
        return record.binding
    }

    /// Turns the binding off before deleting it, so a failed delete still leaves no usable key.
    /// Throws unless the binding is confirmed absent or off; a read fault is never taken as absence.
    public func withdrawConsent(origin: String, accountId: String) throws {
        try exclusive {
            let name = Self.indexName(origin: origin, accountId: accountId)
            guard let index = try readIndex(name) else { return }
            try writeIndex(name, keyId: index.keyId, generation: index.generation, consent: false)
            try? store.remove(Self.keyName(index.keyId))
        }
    }

    public func remove(origin: String, accountId: String) throws {
        try exclusive {
            let name = Self.indexName(origin: origin, accountId: accountId)
            let index = try? readIndex(name)
            try mapStore { try store.remove(name) }
            if let index { try? store.remove(Self.keyName(index.keyId)) }
        }
    }

    public func removeAll() throws {
        try exclusive {
            try mapStore {
                for name in try store.names(prefix: Self.indexPrefix) { try store.remove(name) }
                for name in try store.names(prefix: Self.keyPrefix) { try store.remove(name) }
            }
        }
    }

    /// Deletes key records that no index points at, such as the old key after a failed delete.
    /// A nested call from a store callback is a no-op: an unpublished key would look like an orphan.
    public func sweepOrphans() {
        try? exclusive {
            guard let names = try? store.names(prefix: Self.keyPrefix) else { return }
            for name in names {
                guard let data = try? store.load(name) else { continue }
                if let record = Self.decodeKey(data), name == Self.keyName(record.binding.keyId),
                   lookup(keyId: record.binding.keyId) != nil { continue }
                try? store.remove(name)
            }
        }
    }

    /// Runs a mutation under the process-wide lock. A nested mutation on the same thread throws `.store`
    /// before touching the store, so it can never report a success that the outer operation then overwrites.
    private func exclusive<T>(_ body: () throws -> T) throws -> T {
        let thread = Thread.current.threadDictionary
        guard thread[Self.activeKey] == nil else { throw PushKeyCustodyError.store }
        return try Self.lock.withLock {
            thread[Self.activeKey] = true
            defer { thread.removeObject(forKey: Self.activeKey) }
            return try body()
        }
    }

    private func replace(origin: String, accountId: String, rotating: Bool) throws -> PushKeyBinding {
        let owner = Self.indexName(origin: origin, accountId: accountId)
        let previous = try readIndex(owner)
        let keyId = try freshKeyId()
        let binding = PushKeyBinding(keyId: keyId, generation: (previous?.generation ?? 0) + 1,
                                     authSecret: Self.randomBytes(16), privateKey: P256.KeyAgreement.PrivateKey())
        let keyName = Self.keyName(keyId)
        try mapStore { try store.save(Self.encodeKey(binding, owner: owner), name: keyName) }
        do {
            // A rotate never grants consent: re-check it before publishing the new key.
            if rotating, try readIndex(owner)?.consent != true { throw PushKeyCustodyError.consent }
            try writeIndex(owner, keyId: keyId, generation: binding.generation, consent: true)
        } catch {
            try? store.remove(keyName)
            throw error
        }
        if let previous, previous.keyId != keyId { try? store.remove(Self.keyName(previous.keyId)) }
        return binding
    }

    private func freshKeyId() throws -> Data {
        for _ in 0 ..< 4 {
            let id = newKeyId()
            guard id.count == 16 else { continue }
            let existing: Data?
            do { existing = try store.load(Self.keyName(id)) } catch { throw PushKeyCustodyError.store }
            if existing == nil { return id }
        }
        throw PushKeyCustodyError.collision
    }

    private struct Index { let keyId: Data; let generation: UInt64; let consent: Bool }

    private func readIndex(_ name: String) throws -> Index? {
        let loaded: Data?
        do { loaded = try store.load(name) } catch { throw PushKeyCustodyError.store }
        guard let data = loaded else { return nil }
        let bytes = [UInt8](data)
        guard bytes.count == 26, bytes[0] == Self.version, bytes[25] <= 1 else {
            try? store.remove(name)
            return nil
        }
        return Index(keyId: Data(bytes[1 ..< 17]), generation: Self.readUInt64(bytes[17 ..< 25]), consent: bytes[25] == 1)
    }

    private func writeIndex(_ name: String, keyId: Data, generation: UInt64, consent: Bool) throws {
        let data = Data([Self.version]) + keyId + Self.uint64Bytes(generation) + Data([consent ? 1 : 0])
        try mapStore { try store.save(data, name: name) }
    }

    private func mapStore(_ body: () throws -> Void) throws {
        do { try body() } catch { throw PushKeyCustodyError.store }
    }

    /// Key record: version, keyId(16), generation(8), authSecret(16), private key(32), owner index name.
    private static func encodeKey(_ binding: PushKeyBinding, owner: String) -> Data {
        Data([version]) + binding.keyId + uint64Bytes(binding.generation) + binding.authSecret
            + binding.privateKey.rawRepresentation + Data(owner.utf8)
    }

    private static func decodeKey(_ data: Data) -> (binding: PushKeyBinding, owner: String)? {
        let bytes = [UInt8](data)
        guard bytes.count > 73, bytes[0] == version,
              let key = try? P256.KeyAgreement.PrivateKey(rawRepresentation: Data(bytes[41 ..< 73])),
              let owner = String(bytes: bytes[73...], encoding: .utf8), owner.hasPrefix(indexPrefix) else { return nil }
        let binding = PushKeyBinding(keyId: Data(bytes[1 ..< 17]), generation: readUInt64(bytes[17 ..< 25]),
                                     authSecret: Data(bytes[25 ..< 41]), privateKey: key)
        return (binding, owner)
    }

    private static func uint64Bytes(_ value: UInt64) -> Data { withUnsafeBytes(of: value.bigEndian) { Data($0) } }
    private static func readUInt64(_ bytes: ArraySlice<UInt8>) -> UInt64 { bytes.reduce(0) { $0 << 8 | UInt64($1) } }
    private static func hex(_ data: Data) -> String { data.map { String(format: "%02x", $0) }.joined() }

    public static func randomBytes(_ count: Int) -> Data {
        var generator = SystemRandomNumberGenerator()
        return Data((0 ..< count).map { _ in UInt8.random(in: 0 ... 255, using: &generator) })
    }
}
