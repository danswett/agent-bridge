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
        guard zip(commitment, expectedCommitment).reduce(UInt8(0), { (sum: UInt8, pair: (UInt8, UInt8)) in sum | (pair.0 ^ pair.1) }) == 0 else { throw AccountKeyFailure(code: "commitment") }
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

/// The account key's Phase 1 grantless profile, as the PWA keyring keeps it (docs/protocol/session-list-sync.md).
/// Unlike account-key.md's signed, roster-authenticated manifest, `manifest/p1` is unsigned: its only admission is
/// the relay's same-account check, and a holder wraps the epoch key to any pending device. The manifest hash binds
/// only the fields that never change (account, epoch, commitment), so moving a device into holders needs no rewrap.
public enum AccountKeyP1 {
    public static let id = "p1", generation = String(repeating: "0", count: 32)
    public static let maximumHolders = 64, maximumPending = 16

    private static func hash(_ name: String, _ parts: [Data]) -> String {
        RelayWire.hex(Data(SHA256.hash(data: AccountKey.frame([Data("agent-bridge account p1 \(name) v1".utf8)] + parts))))
    }

    /// The kept key's local name; its value is the 16-byte epoch then the 32-byte epoch key, as AccountKeyring.cs.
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

/// `waiting`: no holder has wrapped to this device yet, or the relay answered `needs-device-approval`.
public enum AccountKeyringPull: Sendable, Equatable { case ready(epochKey: Data, epoch: String), waiting, unavailable(String) }

/// Phase 1 grantless keying (`AccountKeyP1`); trust is the relay's same-account admission, not a signed roster.
public actor AccountKeyring {
    private let records: any AccountRecords
    private let device: NoiseKeyPair
    private let account: String
    private let store: any AccountKeyStore
    /// The epoch whose own wrap (§4) this device has confirmed on the relay; until then each pass retries it.
    private var selfWrapped: String?

    public init(records: any AccountRecords, device: NoiseKeyPair, account: String, store: any AccountKeyStore) {
        (self.records, self.device, self.account, self.store) = (records, device, account, store)
    }

    private func keyContext(_ epoch: String) -> AccountKeyContext { AccountKeyContext(account: account, generation: AccountKeyP1.generation, epoch: epoch) }

    /// The relay holds this device for approval (session-list-sync.md): the pass stops before any further write.
    private struct NeedsApproval: Error {}

    private func get(_ kind: String, _ id: String) async throws -> AccountRecordResult {
        try await approved(records.recordGet(kind: kind, id: id))
    }

    private func put(_ kind: String, _ id: String, version: Int64, body: Data) async throws -> AccountRecordResult {
        try await approved(records.recordPut(kind: kind, id: id, expectedVersion: version, body: body))
    }

    private func approved(_ reply: AccountRecordResult) throws -> AccountRecordResult {
        if reply.error == "needs-device-approval" { throw NeedsApproval() }
        return reply
    }

    /// One pass. A relay read that throws propagates, as the PWA's rejection does. `needs-device-approval` on any
    /// record get or put is `waiting` (session-list-sync.md, order-roam.js orderTransport); the PWA keyring reports
    /// it as unavailable, which the spec supersedes.
    public func pull() async throws -> AccountKeyringPull {
        do {
            return try await pass()
        } catch is NeedsApproval {
            return .waiting
        }
    }

    private func pass() async throws -> AccountKeyringPull {
        let got = try await get("manifest", AccountKeyP1.id)
        if got.error == "not-found" { return try await create() }
        if let error = got.error { return .unavailable(error) }
        guard let manifest = AccountKeyP1.read(got.body ?? Data(), account: account) else { return .unavailable("manifest") }
        let hash = try AccountKeyP1.manifestHash(manifest), me = device.deviceID
        let known = manifest.holders.contains(me) || manifest.pending.contains { $0.id == me }
        var key = try await kept(manifest)
        if key == nil, known {
            // Only an absent wrap is a wait; any other refusal is the relay saying no, which the caller must see.
            let wrap = try await get("keywrap", me)
            if let error = wrap.error, error != "not-found" { return .unavailable(error) }
            key = try await unwrap(manifest, hash: hash, wrap: wrap)
            if key != nil { selfWrapped = manifest.epoch }
        }
        guard let key else { if !known { try await ask(manifest, version: got.version) }; return .waiting }
        if manifest.holders.contains(me), selfWrapped != manifest.epoch, try await ensureSelfWrap(manifest, hash: hash, key: key) {
            selfWrapped = manifest.epoch
        }
        if manifest.holders.contains(me), !manifest.pending.isEmpty || manifest.dropped > 0 { try await serve(manifest, version: got.version, hash: hash, key: key) }
        return .ready(epochKey: key, epoch: manifest.epoch)
    }

    /// A kept key counts only for the manifest's epoch and commitment; any other is stale and goes.
    private func kept(_ manifest: AccountKeyManifest) async throws -> Data? {
        let name = AccountKeyP1.storeName(account)
        guard let value = try await store.get(name) else { return nil }
        let key = Data(value.suffix(32))
        if value.count == 48, RelayWire.hex(Data(value.prefix(16))) == manifest.epoch,
           let commitment = try? AccountKey.keyCommitment(epochKey: key, context: keyContext(manifest.epoch)),
           BridgeBase64URL.encode(commitment) == manifest.commitment { return key }
        try await store.delete(name); return nil
    }

    private func wrapContext(_ manifest: AccountKeyManifest, id: String, point: Data, hash: String) -> AccountKeyWrapContext {
        AccountKeyWrapContext(key: keyContext(manifest.epoch), recipient: id, add: AccountKeyP1.addHash(point), manifestHash: hash)
    }

    private func unwrap(_ manifest: AccountKeyManifest, hash: String, wrap: AccountRecordResult) async throws -> Data? {
        guard wrap.error == nil, let body = wrap.body, body.count == AccountKey.wrapSize,
              let commitment = BridgeBase64URL.decode(manifest.commitment) else { return nil }
        let context = wrapContext(manifest, id: device.deviceID, point: device.publicKey, hash: hash)
        guard let key = try? AccountKey.unwrap(device: device, context: context, sealed: body, expectedCommitment: commitment) else { return nil }
        try await store.put(AccountKey.raw(manifest.epoch, 16) + key, name: AccountKeyP1.storeName(account)); return key
    }

    private func create() async throws -> AccountKeyringPull {
        let key = SymmetricKey(size: .bits256).withUnsafeBytes { Data($0) }
        let rawEpoch = SymmetricKey(size: .bits128).withUnsafeBytes { Data($0) }, epoch = RelayWire.hex(rawEpoch)
        let commitment = try BridgeBase64URL.encode(AccountKey.keyCommitment(epochKey: key, context: keyContext(epoch)))
        let manifest = AccountKeyManifest(account: account, epoch: epoch, commitment: commitment, holders: [device.deviceID], pending: [])
        let made = try await put("manifest", AccountKeyP1.id, version: 0, body: AccountKeyP1.encode(manifest))
        // Another device created it first: its key is the account's, so this candidate goes unused.
        if made.error == "conflict" { return try await pass() }
        if let error = made.error { return .unavailable(error) }
        // The manifest is published, so the key must outlive this pass. Its own wrap (§4) goes first: a failed
        // local store then throws and the next pass unwraps it. The key is kept even when the wrap fails, and that
        // failure throws too, so the caller never runs on a key the relay cannot give back.
        var wrapped = false
        var wrapFailure: (any Error)?
        do {
            wrapped = try await wrapTo(manifest, hash: AccountKeyP1.manifestHash(manifest), key: key, id: device.deviceID, point: device.publicKey)
        } catch {
            wrapFailure = error
        }
        try await store.put(rawEpoch + key, name: AccountKeyP1.storeName(account))
        if let wrapFailure { throw wrapFailure }
        guard wrapped else { throw AccountKeyFailure(code: "self-wrap") }
        selfWrapped = epoch
        return .ready(epochKey: key, epoch: epoch)
    }

    /// A conflict means another device changed it; the next pass reads it again.
    private func ask(_ manifest: AccountKeyManifest, version: Int64) async throws {
        guard manifest.pending.count < AccountKeyP1.maximumPending, manifest.holders.count < AccountKeyP1.maximumHolders else { return }
        var next = manifest; next.pending.append(AccountKeyPending(id: device.deviceID, dh: BridgeBase64URL.encode(device.publicKey)))
        _ = try await put("manifest", AccountKeyP1.id, version: version, body: AccountKeyP1.encode(next))
    }

    private func wrapTo(_ manifest: AccountKeyManifest, hash: String, key: Data, id: String, point: Data) async throws -> Bool {
        let sealed = try AccountKey.wrap(epochKey: key, context: wrapContext(manifest, id: id, point: point, hash: hash), recipientPoint: point)
        let current = try await get("keywrap", id)
        if let error = current.error, error != "not-found" { return false }
        return try await put("keywrap", id, version: current.error == nil ? current.version : 0, body: sealed).error == nil
    }

    /// A holder whose own wrap is missing or not this key's (a failed create, an older wrap) writes it again, so a
    /// cleared store can still unwrap the key. False leaves it for the next pass.
    private func ensureSelfWrap(_ manifest: AccountKeyManifest, hash: String, key: Data) async throws -> Bool {
        let me = device.deviceID
        let wrap = try await get("keywrap", me)
        if let error = wrap.error, error != "not-found" { return false }
        if wrap.error == nil, let body = wrap.body, body.count == AccountKey.wrapSize,
           let commitment = BridgeBase64URL.decode(manifest.commitment),
           (try? AccountKey.unwrap(device: device, context: wrapContext(manifest, id: me, point: device.publicKey, hash: hash), sealed: body, expectedCommitment: commitment)) != nil
        {
            return true
        }
        do {
            return try await wrapTo(manifest, hash: hash, key: key, id: me, point: device.publicKey)
        } catch let held as NeedsApproval {
            throw held
        } catch {
            return false
        }
    }

    /// Wraps to every pending device, then moves those it wrapped to into holders (§6 Flow 3).
    private func serve(_ manifest: AccountKeyManifest, version: Int64, hash: String, key: Data) async throws {
        var moved: [String] = []
        for pending in manifest.pending where manifest.holders.count + moved.count < AccountKeyP1.maximumHolders {
            // Phase 2 hook: require pending.id's ACTIVE roster admission here before wrapping (account-key.md §6).
            guard let point = BridgeBase64URL.decode(pending.dh) else { continue }
            let wrapped: Bool
            do {
                wrapped = try await wrapTo(manifest, hash: hash, key: key, id: pending.id, point: point)
            } catch let held as NeedsApproval {
                throw held
            } catch {
                wrapped = false
            }
            if wrapped { moved.append(pending.id) }
        }
        if moved.isEmpty, manifest.dropped == 0 { return }
        var next = manifest; next.holders += moved
        next.pending.removeAll { moved.contains($0.id) }
        _ = try await put("manifest", AccountKeyP1.id, version: version, body: AccountKeyP1.encode(next))
    }
}
