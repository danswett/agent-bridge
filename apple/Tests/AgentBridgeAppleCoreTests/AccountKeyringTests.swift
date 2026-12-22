@testable import AgentBridgeAppleCore
import Foundation
import Testing

/// Relay account records in memory, compare-and-swap by kind/id as the relay keeps them.
private actor MemoryRecords: AccountRecords {
    private var rows: [String: (version: Int64, body: Data)]
    private let refusal: String?
    init(_ rows: [String: (version: Int64, body: Data)] = [:], refusal: String? = nil) { (self.rows, self.refusal) = (rows, refusal) }

    func recordGet(kind: String, id: String) -> AccountRecordResult {
        rows[kind + "/" + id].map { AccountRecordResult(error: refusal, version: $0.version, body: refusal == nil ? $0.body : nil) } ?? AccountRecordResult(error: refusal ?? "not-found", version: 0, body: nil)
    }

    func recordPut(kind: String, id: String, expectedVersion: Int64, body: Data) -> AccountRecordResult {
        let current = rows[kind + "/" + id]?.version ?? 0
        guard refusal == nil, current == expectedVersion else { return AccountRecordResult(error: refusal ?? "conflict", version: current, body: nil) }
        rows[kind + "/" + id] = (current + 1, body); return AccountRecordResult(error: nil, version: current + 1, body: nil)
    }

    func body(_ key: String) -> Data? { rows[key]?.body }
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

private func keyring(_ records: any AccountRecords, _ device: NoiseKeyPair, _ store: MemoryAccountKeyStore = MemoryAccountKeyStore()) -> AccountKeyring { AccountKeyring(records: records, device: device, account: P1.account, store: store) }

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
    #expect(await records.recordPut(kind: "manifest", id: "p1", expectedVersion: 3, body: AccountKeyP1.encode(manifest)).error == nil)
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
    #expect(try await keyring(MemoryRecords(refusal: "unavailable"), NoiseKeyPair(), store).pull() == .unavailable("unavailable"))
    #expect(await store.values.isEmpty)
}

/// session-list-sync.md: `needs-device-approval` on any record get or put waits, and nothing is written after it.
@Test func needsDeviceApprovalOnAManifestOrKeywrapReplyWaitsAndKeepsNothing() async throws {
    let store = MemoryAccountKeyStore()
    #expect(try await keyring(MemoryRecords(refusal: "needs-device-approval"), NoiseKeyPair(), store).pull() == .waiting)
    let held = P1.records(served: true)
    #expect(try await keyring(ApprovalOnly(held, kind: "keywrap"), P1.device(2), store).pull() == .waiting)
    #expect(try await keyring(ApprovalOnly(MemoryRecords(), kind: "manifest", puts: true), NoiseKeyPair(), store).pull() == .waiting)
    #expect(await store.values.isEmpty)
    #expect(try await keyring(held, P1.device(2), store).pull() == P1.ready, "the next pass reads the key")
}

/// Answers `error` (`needs-device-approval` by default) to one kind's gets (or puts) and passes the rest through.
private struct ApprovalOnly: AccountRecords {
    let inner: MemoryRecords, kind: String, puts: Bool, error: String
    init(_ inner: MemoryRecords, kind: String, puts: Bool = false, error: String = "needs-device-approval") {
        (self.inner, self.kind, self.puts, self.error) = (inner, kind, puts, error)
    }

    func recordGet(kind: String, id: String) async -> AccountRecordResult {
        kind == self.kind && !puts ? AccountRecordResult(error: error, version: 0, body: nil) : await inner.recordGet(kind: kind, id: id)
    }

    func recordPut(kind: String, id: String, expectedVersion: Int64, body: Data) async -> AccountRecordResult {
        kind == self.kind && puts ? AccountRecordResult(error: error, version: 0, body: nil) : await inner.recordPut(kind: kind, id: id, expectedVersion: expectedVersion, body: body)
    }
}

/// A creator's own wrap is how it gets the key back: refused, the pull throws, and the key is still kept.
@Test func aCreatorWhoseOwnWrapIsRefusedThrowsYetKeepsItsKeyForTheNextPass() async throws {
    let records = MemoryRecords(), device = NoiseKeyPair(), store = MemoryAccountKeyStore()
    var failed = false
    do {
        _ = try await keyring(PutRefused(records, kind: "keywrap"), device, store).pull()
    } catch {
        failed = true
    }
    #expect(failed, "a key the relay cannot give back is not reported ready")
    #expect(await records.body("manifest/p1") != nil)
    #expect(await store.values[AccountKeyP1.storeName(P1.account)]?.count == 48)
    #expect(await records.body("keywrap/\(device.deviceID)") == nil)
    #expect(try await keyring(records, device, store).pull() != .waiting)
    #expect(await records.body("keywrap/\(device.deviceID)")?.count == AccountKey.wrapSize, "the next pass writes the missing wrap")
}

/// Only an absent keywrap is a wait: a known device whose wrap read is refused reports the refusal.
@Test func aKnownDeviceWhoseKeywrapReadIsRefusedIsUnavailableNotWaiting() async throws {
    let records = ApprovalOnly(P1.records(served: true), kind: "keywrap", error: "unavailable")
    #expect(try await keyring(records, P1.device(2)).pull() == .unavailable("unavailable"))
}

/// A creator that cannot keep its key throws, and the next pass unwraps it from its own wrap.
@Test func aCreatorThatCannotKeepItsKeyThrowsAndTheNextPassUnwrapsIt() async throws {
    let records = MemoryRecords(), device = NoiseKeyPair(), store = MemoryAccountKeyStore()
    var failed = false
    do {
        _ = try await AccountKeyring(records: records, device: device, account: P1.account, store: FullStore()).pull()
    } catch {
        failed = true
    }
    #expect(failed)
    #expect(try await keyring(records, device, store).pull() != .waiting)
    #expect(await store.values[AccountKeyP1.storeName(P1.account)]?.count == 48)
}

/// Refuses one kind's puts as `unavailable` and passes the rest through.
private struct PutRefused: AccountRecords {
    let inner: MemoryRecords, kind: String
    init(_ inner: MemoryRecords, kind: String) { (self.inner, self.kind) = (inner, kind) }

    func recordGet(kind: String, id: String) async -> AccountRecordResult {
        await inner.recordGet(kind: kind, id: id)
    }

    func recordPut(kind: String, id: String, expectedVersion: Int64, body: Data) async -> AccountRecordResult {
        kind == self.kind ? AccountRecordResult(error: "unavailable", version: 0, body: nil) : await inner.recordPut(kind: kind, id: id, expectedVersion: expectedVersion, body: body)
    }
}

/// A key store that keeps nothing: every put throws.
private actor FullStore: AccountKeyStore {
    struct Full: Error {}
    func get(_: String) -> Data? { nil }
    func put(_: Data, name _: String) throws { throw Full() }
    func delete(_: String) {}
}
