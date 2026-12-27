import CryptoKit
import Foundation

/// An account key refusal, as account-key.js's codes (`context`, `length`, `point`, `recipient`, `format`, `epoch`, …).
public struct AccountKeyFailure: Error, Equatable, Sendable { public let code: String }

/// A wrap's context (account-key.md §4): the recipient's device id, its add hash and the manifest hash, in lowercase hex.
public struct AccountKeyWrapContext: Sendable, Equatable {
    public var key: AccountKeyContext
    public var recipient: String
    public var add: String
    public var manifestHash: String

    public init(key: AccountKeyContext, recipient: String, add: String, manifestHash: String) {
        (self.key, self.recipient, self.add, self.manifestHash) = (key, recipient, add, manifestHash)
    }
}

/// The epoch key's commitment and wraps (account-key.md §3-4), as pwa/js/account-key.js.
public enum AccountKey {
    static let wrapSize = 163
    private static let magic = Data([0x41, 0x42, 0x4B, 0x57, 1, 0])

    static func frame(_ parts: [Data]) -> Data {
        parts.reduce(into: Data()) { (out: inout Data, part: Data) in out += withUnsafeBytes(of: UInt32(part.count).bigEndian) { Data($0) } + part }
    }

    static func raw(_ hex: String, _ size: Int) throws -> Data {
        guard hex.utf8.count == size * 2, hex.utf8.allSatisfy({ (48 ... 57).contains($0) || (97 ... 102).contains($0) }), let bytes = try? RelayWire.unhex(hex) else { throw AccountKeyFailure(code: "context") }
        return bytes
    }

    private static func parts(_ context: AccountKeyContext, _ name: String) throws -> ([Data], Data) {
        guard (1 ... 20).contains(context.account.utf8.count), context.account.utf8.allSatisfy({ (48 ... 57).contains($0) }) else { throw AccountKeyFailure(code: "context") }
        let (epoch, _) = try (raw(context.epoch, 16), raw(context.generation, 16))
        return ([Data("agent-bridge account \(name) v1".utf8), Data(context.account.utf8), Data(context.generation.utf8)], epoch)
    }

    private static func wrapParts(_ context: AccountKeyWrapContext) throws -> (Data, Data) {
        _ = try (parts(context.key, ""), raw(context.manifestHash, 32))
        return try (raw(context.recipient, 16), raw(context.add, 32))
    }

    public static func keyCommitment(epochKey: Data, context: AccountKeyContext) throws -> Data {
        guard epochKey.count == 32 else { throw AccountKeyFailure(code: "length") }
        let (head, epoch) = try parts(context, "key commitment")
        return Data(SHA256.hash(data: frame(head + [epoch, epochKey])))
    }

    private static func kek(_ own: NoiseKeyPair, point: Data, ephemeral: Data, _ context: AccountKeyWrapContext, recipient: Data, add: Data) throws -> SymmetricKey {
        guard let shared = try? own.sharedSecret(with: point) else { throw AccountKeyFailure(code: "point") }
        let (head, epoch) = try parts(context.key, "key wrap salt")
        let info = frame([Data("agent-bridge account key wrap v1".utf8), recipient, add, ephemeral])
        return HKDF<SHA256>.deriveKey(inputKeyMaterial: SymmetricKey(data: shared), salt: Data(SHA256.hash(data: frame(head + [epoch]))), info: info, outputByteCount: 32)
    }

    private static func aad(_ context: AccountKeyWrapContext, _ header: Data) throws -> Data {
        let (head, _) = try parts(context.key, "key wrap aad")
        return try frame(head + [raw(context.manifestHash, 32), raw(context.add, 32), Data(header.prefix(103))])
    }

    public static func wrap(epochKey: Data, context: AccountKeyWrapContext, recipientPoint: Data) throws -> Data {
        let (recipient, add) = try wrapParts(context)
        guard recipientPoint.count == 65, epochKey.count == 32 else { throw AccountKeyFailure(code: "length") }
        guard (try? NoiseKeyPair.validatePublicKey(recipientPoint)) != nil else { throw AccountKeyFailure(code: "point") }
        guard Data(SHA256.hash(data: recipientPoint).prefix(16)) == recipient else { throw AccountKeyFailure(code: "recipient") }
        let ephemeral = NoiseKeyPair(), nonce = AES.GCM.Nonce()
        let header = try magic + raw(context.key.epoch, 16) + recipient + ephemeral.publicKey + nonce.withUnsafeBytes { Data($0) }
        let key = try kek(ephemeral, point: recipientPoint, ephemeral: ephemeral.publicKey, context, recipient: recipient, add: add)
        let box = try AES.GCM.seal(epochKey, using: key, nonce: nonce, authenticating: aad(context, header))
        return header + box.ciphertext + box.tag
    }

    /// Two key commitments match only as exactly 32 bytes each, compared in fixed time.
    static func sameCommitment(_ a: Data, _ b: Data) -> Bool {
        a.count == 32 && b.count == 32 && zip(a, b).reduce(UInt8(0)) { (sum: UInt8, pair: (UInt8, UInt8)) in sum | (pair.0 ^ pair.1) } == 0
    }

    /// `expectedCommitment` must come from the current manifest, never the wrap.
    public static func unwrap(device: NoiseKeyPair, context: AccountKeyWrapContext, sealed: Data, expectedCommitment: Data) throws -> Data {
        let (recipient, add) = try wrapParts(context)
        let object = Data(sealed), epoch = try raw(context.key.epoch, 16)
        guard object.count == wrapSize, expectedCommitment.count == 32 else { throw AccountKeyFailure(code: "length") }
        guard object.prefix(6) == magic else { throw AccountKeyFailure(code: "format") }
        guard object[6 ..< 22] == epoch else { throw AccountKeyFailure(code: "epoch") }
        guard object[22 ..< 38] == recipient else { throw AccountKeyFailure(code: "recipient") }
        let point = Data(object[38 ..< 103]), key = try kek(device, point: point, ephemeral: point, context, recipient: recipient, add: add)
        let box = try AES.GCM.SealedBox(nonce: AES.GCM.Nonce(data: object[103 ..< 115]), ciphertext: object[115 ..< 147], tag: object[147...])
        guard let epochKey = try? AES.GCM.open(box, using: key, authenticating: aad(context, object)) else { throw AccountKeyFailure(code: "tag") }
        let commitment = try keyCommitment(epochKey: epochKey, context: context.key)
        guard sameCommitment(commitment, expectedCommitment) else { throw AccountKeyFailure(code: "commitment") }
        return epochKey
    }
}

/// A pending device in a P1 manifest: its id and base64url P-256 point.
public struct AccountKeyPending: Sendable, Equatable {
    public let id: String
    public let dh: String
}

/// The P1 manifest (record `manifest/p1`); as read, `dropped` counts pending entries whose point is not their id's.
public struct AccountKeyManifest: Sendable, Equatable {
    public var account: String
    public var epoch: String
    public var commitment: String
    public var holders: [String]
    public var pending: [AccountKeyPending]
    public var dropped = 0
}

/// The account key's Phase 1 grantless profile (account-key.md §6), as pwa/js/account-keyring.js.
public enum AccountKeyP1 {
    public static let id = "p1", generation = String(repeating: "0", count: 32)
    public static let maximumHolders = 64, maximumPending = 16

    private static func hash(_ name: String, _ parts: [Data]) -> String {
        RelayWire.hex(Data(SHA256.hash(data: AccountKey.frame([Data("agent-bridge account p1 \(name) v1".utf8)] + parts))))
    }

    /// The kept key's local name; its value is the 16-byte epoch then the 32-byte epoch key, then 1 while staged, as AccountKeyring.cs.
    public static func storeName(_ account: String) -> String { "account-key-p1:\(account)" }
    public static func addHash(_ point: Data) -> String { hash("add", [point]) }
    public static func deviceID(_ point: Data) -> String { RelayWire.hex(Data(SHA256.hash(data: point).prefix(16))) }
    static func isID(_ text: String) -> Bool { (try? AccountKey.raw(text, 16)) != nil }
    private static func keys(_ node: JSONNode) -> [String]? { node.pairs?.map(\.0) }

    /// Only the fields that never change, so moving an id from pending to holders needs no rewrap.
    public static func manifestHash(_ manifest: AccountKeyManifest) throws -> String {
        guard let commitment = BridgeBase64URL.decode(manifest.commitment) else { throw AccountKeyFailure(code: "context") }
        return try hash("manifest", [Data(manifest.account.utf8), AccountKey.raw(manifest.epoch, 16), commitment])
    }

    /// Canonical JSON: sorted keys, no whitespace. Every value is digits, hex or base64url.
    public static func encode(_ manifest: AccountKeyManifest) -> Data {
        let holders = manifest.holders.map { "\"\($0)\"" }.joined(separator: ",")
        let pending = manifest.pending.map { "{\"dh\":\"\($0.dh)\",\"id\":\"\($0.id)\"}" }.joined(separator: ",")
        return Data("{\"account\":\"\(manifest.account)\",\"commitment\":\"\(manifest.commitment)\",\"epoch\":\"\(manifest.epoch)\",\"holders\":[\(holders)],\"pending\":[\(pending)],\"v\":\"p1\"}".utf8)
    }

    /// The manifest as stored, or nil if this account cannot use it. A forged pending entry is dropped, not fatal (§6 Flow 3).
    public static func read(_ bytes: Data, account: String) -> AccountKeyManifest? {
        guard let text = String(data: bytes, encoding: .utf8) else { return nil }
        var reader = JSONReader(units: Array(text.utf16))
        guard let root = try? reader.document(), reader.canonical,
              keys(root) == ["account", "commitment", "epoch", "holders", "pending", "v"],
              root["v"]?.text == "p1", root["account"]?.text == account,
              let epoch = root["epoch"]?.text, (try? AccountKey.raw(epoch, 16)) != nil,
              let commitment = root["commitment"]?.text, BridgeBase64URL.decode(commitment)?.count == 32,
              case let .array(holderNodes)? = root["holders"], case let .array(pendingNodes)? = root["pending"]
        else { return nil }
        let holders = holderNodes.compactMap(\.text)
        guard holders.count == holderNodes.count, (1 ... maximumHolders).contains(holders.count), holders.allSatisfy(isID),
              Set(holders).count == holders.count, pendingNodes.count <= maximumPending, pendingNodes.allSatisfy({ keys($0) == ["dh", "id"] }) else { return nil }
        var valid: [AccountKeyPending] = []
        for node in pendingNodes {
            guard let id = node["id"]?.text, isID(id), !holders.contains(id), !valid.contains(where: { $0.id == id }),
                  let dh = node["dh"]?.text, let point = BridgeBase64URL.decode(dh), point.count == 65, (try? NoiseKeyPair.validatePublicKey(point)) != nil, deviceID(point) == id else { continue }
            valid.append(AccountKeyPending(id: id, dh: dh))
        }
        return AccountKeyManifest(account: account, epoch: epoch, commitment: commitment, holders: holders, pending: valid, dropped: pendingNodes.count - valid.count)
    }
}

/// A relay account record outcome: `error` is nil, `not-found`, `conflict` (version is the winner's) or a refusal.
public struct AccountRecordResult: Sendable, Equatable {
    public var error: String?
    public var version: Int64
    public var body: Data?

    public init(error: String? = nil, version: Int64 = 0, body: Data? = nil) {
        (self.error, self.version, self.body) = (error, version, body)
    }
}

/// Account records (devices.md "Sealed record client operations"); a put's expected version 0 means absent.
public protocol AccountRecords: Sendable {
    func recordGet(kind: String, id: String) async throws -> AccountRecordResult
    func recordPut(kind: String, id: String, expectedVersion: Int64, body: Data) async throws -> AccountRecordResult
}

/// This device's own store for kept keys; it never roams.
public protocol AccountKeyStore: Sendable {
    func get(_ name: String) async throws -> Data?; func put(_ value: Data, name: String) async throws; func delete(_ name: String) async throws
}

public actor MemoryAccountKeyStore: AccountKeyStore {
    public private(set) var values: [String: Data] = [:]
    public init() {}
    public func get(_ name: String) -> Data? { values[name] }
    public func put(_ value: Data, name: String) { values[name] = value }
    public func delete(_ name: String) { values[name] = nil }
}

/// Kept keys in this installation's Keychain. scope prefixes every name, so each relay keeps its own.
public struct KeychainAccountKeyStore: AccountKeyStore {
    private let scope: String

    public init(scope: String = "") {
        self.scope = scope
    }

    public func get(_ name: String) throws -> Data? { try BridgeKeychain.load(scope + name) }
    public func put(_ value: Data, name: String) throws { try BridgeKeychain.save(value, name: scope + name) }
    public func delete(_ name: String) throws { try BridgeKeychain.remove(scope + name) }
}

/// One pull pass per account at a time, across keyrings in this process; waiters go in arrival order.
final class AccountKeyringGate: @unchecked Sendable {
    static let shared = AccountKeyringGate()
    private let lock = NSLock()
    private var busy: Set<String> = []
    private var waiters: [String: [CheckedContinuation<Void, Never>]] = [:]

    func enter(_ account: String) async {
        await withCheckedContinuation { (next: CheckedContinuation<Void, Never>) in
            lock.lock()
            if busy.insert(account).inserted { lock.unlock(); next.resume(); return }
            waiters[account, default: []].append(next); lock.unlock()
        }
    }

    func leave(_ account: String) {
        lock.lock()
        guard var queue = waiters[account], !queue.isEmpty else { busy.remove(account); lock.unlock(); return }
        let next = queue.removeFirst()
        waiters[account] = queue.isEmpty ? nil : queue
        lock.unlock(); next.resume()
    }
}

/// `waiting`: no holder has wrapped to this device yet.
public enum AccountKeyringPull: Sendable, Equatable { case ready(epochKey: Data, epoch: String), waiting, unavailable(String) }

/// Phase 1 grantless keying (account-key.md §6), from pwa/js/account-keyring.js; trust is the relay's same-account admission.
public actor AccountKeyring {
    private let records: any AccountRecords
    private let device: NoiseKeyPair
    private let account: String
    private let store: any AccountKeyStore
    /// This device's own keywrap is known to be on the relay (§4 recovery); checked once per keyring.
    private var selfWrapped = false

    public init(records: any AccountRecords, device: NoiseKeyPair, account: String, store: any AccountKeyStore) {
        (self.records, self.device, self.account, self.store) = (records, device, account, store)
    }

    private func keyContext(_ epoch: String) -> AccountKeyContext { AccountKeyContext(account: account, generation: AccountKeyP1.generation, epoch: epoch) }

    /// One pass. A relay read that throws propagates, as the PWA's rejection does.
    /// Passes for one account run one at a time, as AccountKeyring.cs: an actor reenters at each await,
    /// so two first pulls could otherwise stage different keys and one could delete the key the other committed.
    public func pull() async throws -> AccountKeyringPull {
        await AccountKeyringGate.shared.enter(account)
        do {
            let result = try await pass()
            AccountKeyringGate.shared.leave(account); return result
        } catch {
            AccountKeyringGate.shared.leave(account); throw error
        }
    }

    private func pass() async throws -> AccountKeyringPull {
        var got = try await records.recordGet(kind: "manifest", id: AccountKeyP1.id)
        if got.error == "not-found" { return try await create() }
        if let error = got.error { return .unavailable(error) }
        guard var manifest = AccountKeyP1.read(got.body ?? Data(), account: account) else { return .unavailable("manifest") }
        let hash = try AccountKeyP1.manifestHash(manifest), me = device.deviceID
        let known = manifest.holders.contains(me) || manifest.pending.contains { $0.id == me }
        let held = try await kept(manifest)
        var key = held?.key, staged = held?.staged == true
        if key == nil, known {
            switch try await unwrap(manifest, hash: hash) {
            case let .key(unwrapped): key = unwrapped; selfWrapped = true; staged = false
            case let .refused(error): return .unavailable(error)
            case .missing: break
            }
        }
        guard let key else {
            if !known, let refused = try await ask(manifest, version: got.version) { return .unavailable(refused) }
            return .waiting
        }
        // A pending device that unwrapped moves itself to holders (§6 Flow 4); a conflict leaves it for the next pass.
        if manifest.pending.contains(where: { $0.id == me }), manifest.holders.count < AccountKeyP1.maximumHolders {
            var promoted = manifest; promoted.holders.append(me)
            promoted.pending.removeAll { $0.id == me }; promoted.dropped = 0
            let put = try await records.recordPut(kind: "manifest", id: AccountKeyP1.id, expectedVersion: got.version, body: AccountKeyP1.encode(promoted))
            if put.error == nil { manifest = promoted; got.version = put.version }
        }
        if manifest.holders.contains(me), !selfWrapped { try await repairSelfWrap(manifest, hash: hash, key: key) }
        // A staged key is promoted only once its self-wrap is on the relay (or none can be), so a store that
        // forgets every promoted key never drops the only copy of a committed epoch key.
        if staged, selfWrapped || !manifest.holders.contains(me) {
            try await store.put(AccountKey.raw(manifest.epoch, 16) + key, name: AccountKeyP1.storeName(account))
        }
        if manifest.holders.contains(me), !manifest.pending.isEmpty || manifest.dropped > 0 { try await serve(manifest, version: got.version, hash: hash, key: key) }
        return .ready(epochKey: key, epoch: manifest.epoch)
    }

    /// A kept key counts only for the manifest's epoch and commitment; any other is stale and goes.
    /// A staged candidate the manifest commits to is the account's key, but stays staged until pass() sees its self-wrap.
    private func kept(_ manifest: AccountKeyManifest) async throws -> (key: Data, staged: Bool)? {
        let name = AccountKeyP1.storeName(account)
        guard let value = try await store.get(name) else { return nil }
        let bytes = [UInt8](value), staged = bytes.count == 49 && bytes[48] == 1
        let key = Data(bytes.dropFirst(16).prefix(32))
        if bytes.count == 48 || staged, RelayWire.hex(Data(bytes.prefix(16))) == manifest.epoch,
           let commitment = try? AccountKey.keyCommitment(epochKey: key, context: keyContext(manifest.epoch)),
           let expected = BridgeBase64URL.decode(manifest.commitment), AccountKey.sameCommitment(commitment, expected) {
            return (key, staged)
        }
        try await store.delete(name); return nil
    }

    private func wrapContext(_ manifest: AccountKeyManifest, id: String, point: Data, hash: String) -> AccountKeyWrapContext {
        AccountKeyWrapContext(key: keyContext(manifest.epoch), recipient: id, add: AccountKeyP1.addHash(point), manifestHash: hash)
    }

    private enum Unwrapped { case key(Data), refused(String), missing }

    /// A relay refusal is the caller's to report; a missing or unusable wrap only means none yet.
    private func unwrap(_ manifest: AccountKeyManifest, hash: String) async throws -> Unwrapped {
        let wrap = try await records.recordGet(kind: "keywrap", id: device.deviceID)
        if let error = wrap.error, error != "not-found" { return .refused(error) }
        guard wrap.error == nil, let body = wrap.body, body.count == AccountKey.wrapSize,
              let commitment = BridgeBase64URL.decode(manifest.commitment) else { return .missing }
        let context = wrapContext(manifest, id: device.deviceID, point: device.publicKey, hash: hash)
        guard let key = try? AccountKey.unwrap(device: device, context: context, sealed: body, expectedCommitment: commitment) else { return .missing }
        try await store.put(AccountKey.raw(manifest.epoch, 16) + key, name: AccountKeyP1.storeName(account)); return .key(key)
    }

    /// A holder whose own wrap is missing or not this key's (stale, malformed, replaced) rewrites it; a refused read retries next pass.
    private func repairSelfWrap(_ manifest: AccountKeyManifest, hash: String, key: Data) async throws {
        let current = try await records.recordGet(kind: "keywrap", id: device.deviceID)
        if let error = current.error, error != "not-found" { return }
        if current.error == nil, let body = current.body, let commitment = BridgeBase64URL.decode(manifest.commitment),
           (try? AccountKey.unwrap(device: device, context: wrapContext(manifest, id: device.deviceID, point: device.publicKey, hash: hash), sealed: body, expectedCommitment: commitment)) != nil { selfWrapped = true; return }
        selfWrapped = try await wrapTo(manifest, hash: hash, key: key, id: device.deviceID, point: device.publicKey)
    }

    /// The candidate is kept staged before the put, so a put that commits but whose reply is lost still has its key:
    /// a retry reuses it (same key and epoch, same manifest) and a later pass promotes it, as AccountKeyring.cs.
    private func create() async throws -> AccountKeyringPull {
        let name = AccountKeyP1.storeName(account)
        let candidate = try await store.get(name).map { [UInt8]($0) }
        let key: Data, rawEpoch: Data
        if let candidate, candidate.count == 49, candidate[48] == 1 {
            (rawEpoch, key) = (Data(candidate.prefix(16)), Data(candidate.dropFirst(16).prefix(32)))
        } else {
            key = SymmetricKey(size: .bits256).withUnsafeBytes { Data($0) }
            rawEpoch = SymmetricKey(size: .bits128).withUnsafeBytes { Data($0) }
            try await store.put(rawEpoch + key + Data([1]), name: name)
        }
        let epoch = RelayWire.hex(rawEpoch)
        let commitment = try BridgeBase64URL.encode(AccountKey.keyCommitment(epochKey: key, context: keyContext(epoch)))
        let manifest = AccountKeyManifest(account: account, epoch: epoch, commitment: commitment, holders: [device.deviceID], pending: [])
        let put = try await records.recordPut(kind: "manifest", id: AccountKeyP1.id, expectedVersion: 0, body: AccountKeyP1.encode(manifest))
        // Another device created it first: its key is the account's, so this candidate goes unused.
        if put.error == "conflict" { return try await pass() }
        if let error = put.error { return .unavailable(error) }
        // Its own wrap (§4) before the store write, so the key is recoverable if that write fails or storage is cleared.
        // A failed wrap leaves the key staged; a later pass repairs the wrap and promotes it.
        let wrapped = try? await wrapTo(manifest, hash: AccountKeyP1.manifestHash(manifest), key: key, id: device.deviceID, point: device.publicKey)
        selfWrapped = wrapped == true
        if selfWrapped { try await store.put(rawEpoch + key, name: name) }
        return .ready(epochKey: key, epoch: epoch)
    }

    /// The relay's refusal, or nil. A conflict means another device changed it; the next pass reads it again.
    private func ask(_ manifest: AccountKeyManifest, version: Int64) async throws -> String? {
        guard manifest.pending.count < AccountKeyP1.maximumPending, manifest.holders.count < AccountKeyP1.maximumHolders else { return nil }
        var next = manifest; next.pending.append(AccountKeyPending(id: device.deviceID, dh: BridgeBase64URL.encode(device.publicKey)))
        let put = try await records.recordPut(kind: "manifest", id: AccountKeyP1.id, expectedVersion: version, body: AccountKeyP1.encode(next))
        return put.error == "conflict" ? nil : put.error
    }

    private func wrapTo(_ manifest: AccountKeyManifest, hash: String, key: Data, id: String, point: Data) async throws -> Bool {
        let sealed = try AccountKey.wrap(epochKey: key, context: wrapContext(manifest, id: id, point: point, hash: hash), recipientPoint: point)
        let current = try await records.recordGet(kind: "keywrap", id: id)
        if let error = current.error, error != "not-found" { return false }
        return try await records.recordPut(kind: "keywrap", id: id, expectedVersion: current.error == nil ? current.version : 0, body: sealed).error == nil
    }

    /// Wraps to every pending device, then moves those it wrapped to into holders (§6 Flow 3).
    private func serve(_ manifest: AccountKeyManifest, version: Int64, hash: String, key: Data) async throws {
        var moved: [String] = []
        for pending in manifest.pending where manifest.holders.count + moved.count < AccountKeyP1.maximumHolders {
            // Phase 2 hook: require pending.id's ACTIVE roster admission here before wrapping (account-key.md §6).
            guard let point = BridgeBase64URL.decode(pending.dh) else { continue }
            if await (try? wrapTo(manifest, hash: hash, key: key, id: pending.id, point: point)) == true { moved.append(pending.id) }
        }
        if moved.isEmpty, manifest.dropped == 0 { return }
        var next = manifest; next.holders += moved
        next.pending.removeAll { moved.contains($0.id) }
        _ = try await records.recordPut(kind: "manifest", id: AccountKeyP1.id, expectedVersion: version, body: AccountKeyP1.encode(next))
    }
}
