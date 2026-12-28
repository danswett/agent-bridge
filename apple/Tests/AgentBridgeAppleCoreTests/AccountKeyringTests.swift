@testable import AgentBridgeAppleCore
import Foundation
import Testing

/// Relay account records in memory, compare-and-swap by kind/id as the relay keeps them.
private actor MemoryRecords: AccountRecords {
    private var rows: [String: (version: Int64, body: Data)]
    private let refusal: String?
    private var keywrapRefusal: String?
    private var manifestPutRefusal: String?
    private var manifestReplyLost = false
    /// Suspends at every call, as a network round trip does, so concurrent pulls can interleave.
    private let yields: Bool
    init(_ rows: [String: (version: Int64, body: Data)] = [:], refusal: String? = nil, yields: Bool = false) { (self.rows, self.refusal, self.yields) = (rows, refusal, yields) }

    func recordGet(kind: String, id: String) async -> AccountRecordResult {
        if yields { await Task.yield() }
        if kind == "keywrap", let keywrapRefusal { return AccountRecordResult(error: keywrapRefusal, version: 0, body: nil) }
        return rows[kind + "/" + id].map { AccountRecordResult(error: refusal, version: $0.version, body: refusal == nil ? $0.body : nil) } ?? AccountRecordResult(error: refusal ?? "not-found", version: 0, body: nil)
    }

    func recordPut(kind: String, id: String, expectedVersion: Int64, body: Data) async throws -> AccountRecordResult {
        if yields { await Task.yield() }
        let current = rows[kind + "/" + id]?.version ?? 0
        if kind == "manifest", let manifestPutRefusal { return AccountRecordResult(error: manifestPutRefusal, version: current, body: nil) }
        guard refusal == nil, current == expectedVersion else { return AccountRecordResult(error: refusal ?? "conflict", version: current, body: nil) }
        rows[kind + "/" + id] = (current + 1, body)
        if kind == "manifest", manifestReplyLost { manifestReplyLost = false; throw AccountKeyFailure(code: "lost") }
        return AccountRecordResult(error: nil, version: current + 1, body: nil)
    }

    func body(_ key: String) -> Data? { rows[key]?.body }
    func drop(_ key: String) { rows[key] = nil }
    func refuseKeywraps(_ error: String?) { keywrapRefusal = error }
    func refuseManifestPuts(_ error: String?) { manifestPutRefusal = error }
    func loseNextManifestReply() { manifestReplyLost = true }
}

/// A store whose writes fail, as a full or locked Keychain.
private struct FailingStore: AccountKeyStore {
    func get(_: String) -> Data? { nil }
    /// Staging (49 bytes) works; only the final 48-byte write fails.
    func put(_ value: Data, name _: String) throws { if value.count == 48 { throw AccountKeyFailure(code: "store") } }
    func delete(_: String) {}
}

/// tests/fixtures/account-keyring-p1.json: rows pwa/js/account-keyring.js wrote for the public test scalars 3 and 2.
private enum P1 {
    static let account = "12345", epoch = "2573444d34e18ff24ca3a3fd49b2de97", commitment = "QRBGuxn8uKBrvY9tcEHk8PynM0eiYD0fTaMfUGLDHYc"
    static let holder = "89896264c58fca553508257b18703781", asker = "a9f300eb5960e89133af7362011a1e26"
    static let epochKey = hex("06f19fe7311e0afad10747ab482e39ebd16a200d935e56d089ca5aea63cc9483")
    static let ready = AccountKeyringPull.ready(epochKey: epochKey, epoch: epoch)
    static let pending = manifest(holders: #""\#(holder)""#, pending: #"{"dh":"BHzyexiNA09-ilI4AwS1GsPAiWnid_IbNaYLSPxHZpl4B3dVENuO0EApPZrGn3Qw27p9reY86YIpngS3nSJ4c9E","id":"\#(asker)"}"#)
    static let served = manifest(holders: #""\#(holder)","\#(asker)""#, pending: "")
    static let holderWrap = hex("41424b5701002573444d34e18ff24ca3a3fd49b2de9789896264c58fca553508257b18703781047eb44dcc000f5291639907ae088525f463a6842179ff0d48d2feba269231d4bbbca00c247e071f44b9b9c6fe695911b1418755fea81ef35cfce5cc7241917faa35b96a2296d2aecd32e168d44897ccad9ea4efd2acc804118ff8ba2fb5f831a87b582722bd43ea788dc9b197118bcd7c65347aeecec92eabdb9fbe34")
    static let askerWrap = hex("41424b5701002573444d34e18ff24ca3a3fd49b2de97a9f300eb5960e89133af7362011a1e2604161dbee4eab9c190407dda57c83ab1b671049ad8669e524c9c2054b1af83ff9468454c8ac1db4404d8a48807baadbdf9aa8bb94b8f767f52c0fb46bd4fa0530bb5e0cd97886b247fea8f375809c54d45e2dafd1e1962a51ff7f1f65ce85124ea324250839054e350e7d8d2aba83339160b94e7c7031573982d5dd7f3")

    static func manifest(holders: String, pending: String) -> Data { Data(#"{"account":"12345","commitment":"\#(commitment)","epoch":"\#(epoch)","holders":[\#(holders)],"pending":[\#(pending)],"v":"p1"}"#.utf8) }

    static func hex(_ text: String) -> Data { try! RelayWire.unhex(text) }
    static func device(_ scalar: UInt8) -> NoiseKeyPair { try! NoiseKeyPair(rawRepresentation: Data(repeating: 0, count: 31) + [scalar]) }

    static func records(served: Bool) -> MemoryRecords {
        var rows: [String: (version: Int64, body: Data)] = ["keywrap/\(holder)": (1, holderWrap), "manifest/p1": (served ? 3 : 2, served ? self.served : pending)]
        if served { rows["keywrap/\(asker)"] = (1, askerWrap) }
        return MemoryRecords(rows)
    }
}

private func keyring(_ records: MemoryRecords, _ device: NoiseKeyPair, _ store: MemoryAccountKeyStore = MemoryAccountKeyStore()) -> AccountKeyring { AccountKeyring(records: records, device: device, account: P1.account, store: store) }

@Test func thePWAKeyringVectorsMatchAndOnlyACanonicalManifestForThisAccountReads() throws {
    let manifest = try #require(AccountKeyP1.read(P1.pending, account: P1.account))
    #expect(AccountKeyP1.encode(manifest) == P1.pending && manifest.pending.map(\.id) == [P1.asker] && manifest.dropped == 0)
    #expect(try AccountKeyP1.manifestHash(manifest) == "9714e8dcdcdc617b47f941d39b1d4937f87b3e026ae4723fa73d3839e1b04467")
    #expect(AccountKeyP1.addHash(P1.device(2).publicKey) == "f0c33b042af09d716be10782519aaeace5954151842fe7d99f7972c76c058da5")
    #expect([P1.device(3).deviceID, P1.device(2).deviceID] == [P1.holder, P1.asker])
    let context = AccountKeyContext(account: P1.account, generation: AccountKeyP1.generation, epoch: P1.epoch)
    #expect(try BridgeBase64URL.encode(AccountKey.keyCommitment(epochKey: P1.epochKey, context: context)) == P1.commitment)
    let spaced = String(decoding: P1.pending, as: UTF8.self).replacingOccurrences(of: ",\"v\"", with: ", \"v\"")
    #expect(AccountKeyP1.read(Data(spaced.utf8), account: P1.account) == nil && AccountKeyP1.read(P1.pending, account: "54321") == nil)
}

@Test func aPWAHolderServesTheAskedDeviceWhichKeepsTheKeyAsEpochThenKey() async throws {
    let records = P1.records(served: false), store = MemoryAccountKeyStore()
    #expect(try await keyring(records, P1.device(3)).pull() == P1.ready)
    #expect(await records.body("manifest/p1") == P1.served)
    #expect(try await keyring(records, P1.device(2), store).pull() == P1.ready)
    #expect(await store.values[AccountKeyP1.storeName(P1.account)] == P1.hex(P1.epoch) + P1.epochKey)
}

@Test func aNewDeviceWaitsUntilAHolderWrapsToItAndTheCreatorRecoversFromItsOwnWrap() async throws {
    let records = MemoryRecords(), first = NoiseKeyPair(), second = NoiseKeyPair(), store = MemoryAccountKeyStore()
    let ready = try await keyring(records, first, store).pull()
    #expect(ready != .waiting)
    #expect(try await keyring(records, second).pull() == .waiting)
    #expect(try await keyring(records, second).pull() == .waiting)
    #expect(try await keyring(records, first, store).pull() == ready)
    #expect(try await keyring(records, second).pull() == ready)
    #expect(try await keyring(records, first).pull() == ready)
}

@Test func aForgedPendingEntryIsDroppedAndNeverWrappedTo() async throws {
    let records = P1.records(served: true), forged = String(repeating: "c", count: 32)
    var manifest = try #require(AccountKeyP1.read(P1.served, account: P1.account))
    manifest.pending = [AccountKeyPending(id: forged, dh: BridgeBase64URL.encode(NoiseKeyPair().publicKey))]
    #expect(try await records.recordPut(kind: "manifest", id: "p1", expectedVersion: 3, body: AccountKeyP1.encode(manifest)).error == nil)
    #expect(try await keyring(records, P1.device(3)).pull() == P1.ready)
    #expect(await records.body("manifest/p1") == P1.served)
    #expect(await records.body("keywrap/\(forged)") == nil)
}

@Test func aKeptKeyThatFailsTheCommitmentIsDiscardedAndARelayRefusalKeepsNothing() async throws {
    let records = P1.records(served: false), store = MemoryAccountKeyStore(), name = AccountKeyP1.storeName(P1.account)
    await store.put(P1.hex(P1.epoch) + Data(repeating: 7, count: 32), name: name)
    #expect(try await keyring(records, NoiseKeyPair(), store).pull() == .waiting)
    let pending = await records.body("manifest/p1").flatMap { AccountKeyP1.read($0, account: P1.account) }?.pending
    #expect(await store.values[name] == nil && pending?.count == 2)
    #expect(try await keyring(MemoryRecords(refusal: "needs-device-approval"), NoiseKeyPair(), store).pull() == .unavailable("needs-device-approval"))
    #expect(await store.values.isEmpty)
}

@Test func aRefusedKeywrapReadIsUnavailableNotWaiting() async throws {
    let records = P1.records(served: true), store = MemoryAccountKeyStore()
    await records.refuseKeywraps("needs-device-approval")
    #expect(try await keyring(records, P1.device(2), store).pull() == .unavailable("needs-device-approval"))
    #expect(await store.values.isEmpty)
    await records.refuseKeywraps(nil)
    #expect(try await keyring(records, P1.device(2), store).pull() == P1.ready)
}

@Test func aHolderMissingItsOwnWrapWritesItSoAClearedStoreRecovers() async throws {
    let records = P1.records(served: true), store = MemoryAccountKeyStore()
    await store.put(P1.hex(P1.epoch) + P1.epochKey, name: AccountKeyP1.storeName(P1.account))
    await records.drop("keywrap/\(P1.holder)")
    #expect(try await keyring(records, P1.device(3), store).pull() == P1.ready)
    #expect(await records.body("keywrap/\(P1.holder)") != nil)
    #expect(try await keyring(records, P1.device(3)).pull() == P1.ready)
}

@Test func aHolderWhoseOwnWrapIsNotThisKeysRewritesItSoAClearedStoreRecovers() async throws {
    let records = P1.records(served: true), store = MemoryAccountKeyStore()
    await store.put(P1.hex(P1.epoch) + P1.epochKey, name: AccountKeyP1.storeName(P1.account))
    #expect(try await records.recordPut(kind: "keywrap", id: P1.holder, expectedVersion: 1, body: P1.askerWrap).error == nil)
    #expect(try await keyring(records, P1.device(3), store).pull() == P1.ready)
    #expect(await records.body("keywrap/\(P1.holder)") != P1.askerWrap)
    #expect(try await keyring(records, P1.device(3)).pull() == P1.ready)
}

@Test func aCreatorWhoseStoreWriteFailsCanStillRecoverFromItsOwnWrap() async throws {
    let records = MemoryRecords(), device = NoiseKeyPair()
    await #expect(throws: AccountKeyFailure.self) { try await AccountKeyring(records: records, device: device, account: P1.account, store: FailingStore()).pull() }
    guard case .ready = try await keyring(records, device).pull() else { Issue.record("the creator could not recover its key"); return }
}

/// A manifest put that commits but whose reply is lost keeps the staged key, so the retry is ready with it (#8259 Q28).
@Test func aCreatorWhoseManifestReplyIsLostKeepsItsStagedKey() async throws {
    let records = MemoryRecords(), device = NoiseKeyPair(), store = MemoryAccountKeyStore()
    await records.loseNextManifestReply()
    await #expect(throws: AccountKeyFailure.self) { try await keyring(records, device, store).pull() }
    guard case .ready = try await keyring(records, device, store).pull() else { Issue.record("the lost-reply key was not kept"); return }
    #expect(await store.values[AccountKeyP1.storeName(P1.account)]?.count == 48)
}

@Test func aRefusedAskIsUnavailableNotWaiting() async throws {
    let records = P1.records(served: false)
    await records.refuseManifestPuts("needs-device-approval")
    #expect(try await keyring(records, NoiseKeyPair()).pull() == .unavailable("needs-device-approval"))
    await records.refuseManifestPuts(nil)
    #expect(try await keyring(records, NoiseKeyPair()).pull() == .waiting)
}

/// A commitment matches only as exactly 32 equal bytes: a short or long one never does, even as a prefix (#8259 review).
@Test func aCommitmentMatchesOnlyAsExactly32EqualBytes() {
    let commitment = Data((0 ..< 32).map { UInt8($0) })
    #expect(AccountKey.sameCommitment(commitment, Data(commitment)))
    #expect(!AccountKey.sameCommitment(commitment, Data(commitment.prefix(31))))
    #expect(!AccountKey.sameCommitment(commitment + Data([0]), commitment + Data([0])))
    #expect(!AccountKey.sameCommitment(Data(), Data()))
    var other = commitment; other[31] ^= 1
    #expect(!AccountKey.sameCommitment(commitment, other))
}

/// A pending device that unwraps its key promotes itself to holder, so the manifest stops asking for it (#8259 Q32 P2).
@Test func aServedPendingDevicePromotesItselfToHolder() async throws {
    let records = MemoryRecords(["keywrap/\(P1.holder)": (1, P1.holderWrap), "keywrap/\(P1.asker)": (1, P1.askerWrap), "manifest/p1": (2, P1.pending)])
    #expect(try await keyring(records, P1.device(2)).pull() == P1.ready)
    #expect(await records.body("manifest/p1") == P1.served)
}

/// Two first pulls for one account at once keep one key: the second waits for the first's pass (#8259 Q32 P1).
@Test func concurrentFirstPullsKeepOneKey() async throws {
    let records = MemoryRecords(yields: true), device = NoiseKeyPair(), store = MemoryAccountKeyStore()
    async let a = keyring(records, device, store).pull()
    async let b = keyring(records, device, store).pull()
    guard case let .ready(first, _) = try await a, case let .ready(second, _) = try await b else { Issue.record("a concurrent first pull was not ready"); return }
    #expect(first == second)
    #expect(await store.values[AccountKeyP1.storeName(P1.account)]?.count == 48)
    guard case let .ready(third, _) = try await keyring(records, device, store).pull() else { Issue.record("the kept key was lost"); return }
    #expect(third == first)
}
