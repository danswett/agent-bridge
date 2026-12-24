import CryptoKit
import Foundation

/// Named-blob storage for push key custody. A7b adds the Keychain-backed store.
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
    case store, malformed, collision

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

/// Red stub for #2444 A7a; the green commit replaces it.
public struct NativePushKeyCustody: Sendable {
    public init(store: any PushKeyStore, newKeyId: @escaping @Sendable () -> Data = { Data(count: 16) }) {}
    static func keyName(_ keyId: Data) -> String { "pushkey:" }
    static func indexName(origin: String, accountId: String) -> String { "pushbind:" }
    public func binding(origin: String, accountId: String) -> PushKeyBinding? { nil }
    public func provision(origin: String, accountId: String) throws -> PushKeyBinding { throw PushKeyCustodyError.store }
    public func rotate(origin: String, accountId: String) throws -> PushKeyBinding { throw PushKeyCustodyError.store }
    public func lookup(keyId: Data) -> PushKeyBinding? { nil }
    public func withdrawConsent(origin: String, accountId: String) throws { throw PushKeyCustodyError.store }
    public func remove(origin: String, accountId: String) throws { throw PushKeyCustodyError.store }
    public func removeAll() throws { throw PushKeyCustodyError.store }
    public func sweepOrphans() {}
}
