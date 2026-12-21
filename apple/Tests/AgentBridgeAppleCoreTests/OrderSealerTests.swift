@testable import AgentBridgeAppleCore
import CryptoKit
import Foundation
import Testing

/// docs/protocol/vectors/account-key.json's record section, AccountKeyTests.cs's record key cases, and
/// pwa/js/order-roam-seal.test.mjs's sealer cases.
private func accountVectors() throws -> [String: Any] {
    var url = URL(fileURLWithPath: #filePath)
    for _ in 0 ..< 4 { url.deleteLastPathComponent() }
    let data = try Data(contentsOf: url.appendingPathComponent("docs/protocol/vectors/account-key.json"))
    return try #require(JSONSerialization.jsonObject(with: data) as? [String: Any])
}

private func string(_ object: Any?, _ key: String) throws -> String {
    try #require((object as? [String: Any])?[key] as? String)
}

private func bytes(_ key: SymmetricKey) -> Data { key.withUnsafeBytes { (raw: UnsafeRawBufferPointer) in Data(raw) } }

private let base = AccountKeyContext(account: "12345", generation: String(repeating: "4", count: 32),
                                     epoch: String(repeating: "2", count: 32))
private let (devA, devB) = (String(repeating: "a", count: 32), String(repeating: "b", count: 32))
private let epochKey = Data(repeating: 7, count: 32)

@Test func accountRecordKeyReplaysTheVector() throws {
    let root = try accountVectors()
    let (c, r) = (root["context"], root["record"])
    let context = try AccountKeyContext(account: string(c, "account"), generation: string(c, "generation"),
                                        epoch: string(c, "epoch"))
    let (kind, id) = try (string(c, "kind"), string(c, "id"))
    #expect(try RelayWire.hex(AccountRecordKey.info(context, kind: kind, id: id)) == string(r, "info"))
    #expect(try string(r, "salt") == context.epoch)
    let ikm = try RelayWire.unhex(string(c, "key"))
    let key = try AccountRecordKey.derive(epochKey: ikm, context: context, kind: kind, id: id)
    #expect(try RelayWire.hex(bytes(key)) == string(r, "key"))
}

@Test func accountRecordKeyDiffersByEveryPartOfItsName() throws {
    func key(_ context: AccountKeyContext, _ kind: String, _ id: String) throws -> Data {
        try bytes(AccountRecordKey.derive(epochKey: epochKey, context: context, kind: kind, id: id))
    }
    var others = [base, base, base]
    others[0].account = "12346"
    others[1].generation = String(repeating: "5", count: 32)
    others[2].epoch = String(repeating: "6", count: 32)
    let mine = try key(base, "order", "yours")
    let variants = try others.map { (c: AccountKeyContext) -> Data in try key(c, "order", "yours") }
        + [key(base, "marker", "yours"), key(base, "order", "another")]
    for variant in variants { #expect(variant != mine) }
}

@Test func accountRecordKeyRefusesContextThenRecordThenLength() {
    func code(_ c: AccountKeyContext, _ kind: String = "order", _ id: String = "yours", _ size: Int = 32) -> String? {
        do { _ = try AccountRecordKey.derive(epochKey: Data(count: size), context: c, kind: kind, id: id); return nil }
        catch { return (error as? AccountRecordKey.Failure)?.code ?? "?" }
    }
    for kind in ["keywrap", "manifest", "fleet", "command"] { #expect(code(base, kind) == "record") }
    for id in ["", "../yours", "a\n", String(repeating: "a", count: 33)] {
        #expect(code(base, "order", id) == "record")
    }
    for size in [0, 16, 24, 31, 33] { #expect(code(base, "order", "yours", size) == "length") }
    var bad = [base, base, base, base]
    bad[0].account = ""
    bad[1].account = "1\n"
    bad[2].generation = String(repeating: "A", count: 32)
    bad[3].epoch = "00"
    for c in bad { #expect(code(c, "fleet", "yours", 0) == "context") }
    #expect(code(base, "fleet", "yours", 0) == "record")
}

private func sealer(_ device: String, key: Data = epochKey) throws -> OrderSealer {
    try OrderSealer(epochKey: key, context: base, kind: "order", id: "p1", deviceID: device,
                    floors: OrderFloors(epoch: base.epoch), clock: { 5 })
}

private func recordKey() throws -> SymmetricKey {
    try AccountRecordKey.derive(epochKey: epochKey, context: base, kind: "order", id: "p1")
}

private let sealContext = RecordSeal.Context(account: "12345", kind: "order", id: "p1")

@Test func orderSealerSpendsCountersAndRefusesAnOlderObject() throws {
    var writer = try sealer(devA)
    let (older, newer) = try (writer.seal("one"), writer.seal("two"))
    #expect(writer.floors.next == 7)
    #expect(writer.floors.seen[devA] == 6)
    var reader = try sealer(devB)
    #expect(try reader.open(newer) == "two")
    #expect(reader.floors.seen[devA] == 6)
    #expect(throws: RecordSeal.Failure.backwardCounter) { _ = try reader.open(older) }
}

@Test func orderSealerWithClearedFloorsChainsPastWhatItReads() throws {
    var writer = try sealer(devA)
    _ = try writer.seal("one")
    let newer = try writer.seal("two")
    var again = try sealer(devA)
    #expect(try again.open(newer) == "two")
    let third = try again.seal("three")
    var reader = try sealer(devB)
    #expect(try reader.open(third) == "three")
    let opened = try RecordSeal.open(key: recordKey(), context: sealContext, sealed: third)
    #expect(opened.counter == 7)
    #expect(opened.predecessor == Data(SHA256.hash(data: newer)))
    #expect(try opened.epochID == RelayWire.unhex(base.epoch))
}

@Test func orderSealerRefusesAnotherKeyEpochOrText() throws {
    var writer = try sealer(devA)
    let body = try writer.seal("one")
    var stranger = try sealer(devB, key: Data(repeating: 8, count: 32))
    #expect(throws: RecordSeal.Failure.badTag) { _ = try stranger.open(body) }
    func object(epoch: Data, _ plaintext: Data) throws -> Data {
        let fields = try RecordSeal.Fields(epochID: epoch, writer: RelayWire.unhex(devA), counter: 9,
                                           predecessor: Data(count: 32))
        return try RecordSeal.seal(key: recordKey(), context: sealContext, fields: fields, plaintext: plaintext)
    }
    var reader = try sealer(devB)
    #expect(throws: RecordSeal.Failure.epoch) { _ = try reader.open(object(epoch: Data(count: 16), Data("x".utf8))) }
    let notText = try object(epoch: RelayWire.unhex(base.epoch), Data([0xFF]))
    #expect(throws: OrderRecordError(code: "bad-json")) { _ = try reader.open(notText) }
    #expect(throws: RecordSeal.Failure.badHeader) {
        _ = try OrderSealer(epochKey: epochKey, context: base, kind: "order", id: "p1", deviceID: "zz",
                            floors: OrderFloors(epoch: base.epoch))
    }
}
/// #9081: pwa/test/unit/order-p1-vector.test.mjs seals docs/protocol/vectors/order-p1.json (the roamed
/// P1 order record); this reader opens it and the fixed nonce re-seals the same bytes, as RecordSealTests.cs does.
@Test func orderSealerOpensThePwaP1VectorAndResealsItExactly() throws {
    var url = URL(fileURLWithPath: #filePath)
    for _ in 0 ..< 4 { url.deleteLastPathComponent() }
    let data = try Data(contentsOf: url.appendingPathComponent("docs/protocol/vectors/order-p1.json"))
    let v = try #require(JSONSerialization.jsonObject(with: data) as? [String: Any])
    let (c, f) = (v["context"], v["fields"])
    let context = try AccountKeyContext(account: string(c, "account"), generation: string(c, "generation"),
                                        epoch: string(c, "epoch"))
    let epochKey = try RelayWire.unhex(string(v, "epochKeyHex"))
    let sealed = try RelayWire.unhex(string(v, "sealedHex"))
    let plaintext = try RelayWire.unhex(string(v, "plaintextHex"))
    var reader = try OrderSealer(epochKey: epochKey, context: context, kind: "order", id: "p1", deviceID: devB,
                                 floors: OrderFloors(epoch: context.epoch))
    #expect(try reader.open(sealed) == String(decoding: plaintext, as: UTF8.self))
    let key = try AccountRecordKey.derive(epochKey: epochKey, context: context, kind: "order", id: "p1")
    #expect(try RelayWire.hex(bytes(key)) == string(v, "recordKeyHex"))
    let name = RecordSeal.Context(account: context.account, kind: "order", id: "p1")
    let opened = try RecordSeal.open(key: key, context: name, sealed: sealed)
    #expect(try RelayWire.hex(opened.writer) == string(f, "writer"))
    #expect(try String(opened.counter) == string(f, "counter"))
    let fields = RecordSeal.Fields(epochID: opened.epochID, writer: opened.writer, counter: opened.counter,
                                   predecessor: opened.predecessor)
    let nonce = try AES.GCM.Nonce(data: RelayWire.unhex(string(v, "nonceHex")))
    #expect(try RecordSeal.seal(key: key, context: name, fields: fields, plaintext: plaintext, nonce: nonce) == sealed)
    #expect(throws: RecordSeal.Failure.badTag) {
        _ = try RecordSeal.open(key: key, context: RecordSeal.Context(account: name.account, kind: "order", id: "yours"),
                                sealed: sealed)
    }
}