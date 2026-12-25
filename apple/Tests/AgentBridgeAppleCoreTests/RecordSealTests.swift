@testable import AgentBridgeAppleCore
import CryptoKit
import Foundation
import Testing

/// docs/protocol/vectors/order-records.json "sealed", read from the file (test key and nonce only) and replayed
/// case for case like tests/AgentBridge.App.Tests/RecordSealTests.cs and pwa/test/unit/record-seal.test.mjs.
enum SealVector {
    static let keyHex = text(section["keyHex"])
    static let context = RecordSeal.Context(account: text(contextJSON["account"]), kind: text(contextJSON["kind"]),
                                            id: text(contextJSON["id"]))
    static let epochID = text(fieldsJSON["epochId"])
    static let writer = text(fieldsJSON["writer"])
    static let counter = number(fieldsJSON["counter"]) ?? 0
    static let predecessor = text(fieldsJSON["predecessor"])
    static let nonceHex = text(section["nonceHex"])
    static let plaintextHex = text(section["plaintextHex"])
    static let headerHex = text(section["headerHex"])
    static let aadHex = text(section["aadHex"])
    static let sealedHex = text(section["sealedHex"])
    static let sha256Hex = text(section["sha256Hex"])

    struct Refused: Sendable, CustomTestStringConvertible {
        var name: String, code: String
        var account: String?, kind: String?, id: String?
        var xorByte: Int?, xorKeyByte: Int?, length: Int?
        var testDescription: String {
            name
        }
    }

    static let refused: [Refused] = cases("refused").map { (row: [String: Any]) -> Refused in
        let moved = row["context"] as? [String: Any] ?? [:]
        return Refused(name: text(row["name"]), code: text(row["code"]), account: moved["account"] as? String,
                       kind: moved["kind"] as? String, id: moved["id"] as? String, xorByte: row["xorByte"] as? Int,
                       xorKeyByte: row["xorKeyByte"] as? Int, length: row["length"] as? Int)
    }

    struct Counter: Sendable {
        var name: String, seen: UInt64, counter: UInt64, code: String?, seenWriter: String?
    }

    static let counters: [Counter] = cases("counters").map { (row: [String: Any]) -> Counter in
        Counter(name: text(row["name"]), seen: number(row["seen"]) ?? 0, counter: number(row["counter"]) ?? 0,
                code: row["code"] as? String, seenWriter: row["seenWriter"] as? String)
    }

    /// A missing file or field reads as empty, so the replay tests fail rather than the test process trapping.
    private static var section: [String: Any] {
        var url = URL(fileURLWithPath: #filePath)
        for _ in 0 ..< 4 {
            url.deleteLastPathComponent()
        }
        let data = (try? Data(contentsOf: url.appendingPathComponent("docs/protocol/vectors/order-records.json"))) ?? Data()
        let root = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
        return root?["sealed"] as? [String: Any] ?? [:]
    }

    private static var contextJSON: [String: Any] {
        section["context"] as? [String: Any] ?? [:]
    }

    private static var fieldsJSON: [String: Any] {
        section["fields"] as? [String: Any] ?? [:]
    }

    private static func cases(_ name: String) -> [[String: Any]] {
        section[name] as? [[String: Any]] ?? []
    }

    private static func text(_ value: Any?) -> String {
        value as? String ?? ""
    }

    /// Counters are decimal uint64 strings, since 9_007_199_254_740_993 is past JSON's exact doubles.
    private static func number(_ value: Any?) -> UInt64? {
        (value as? String).flatMap { UInt64($0) }
    }

    static func hex(_ string: String) -> Data {
        // swiftlint:disable:next force_try
        try! RelayWire.unhex(string)
    }

    static var key: SymmetricKey {
        SymmetricKey(data: hex(keyHex))
    }

    static var sealed: Data {
        hex(sealedHex)
    }

    static var fields: RecordSeal.Fields {
        .init(epochID: hex(epochID), writer: hex(writer), counter: counter, predecessor: hex(predecessor))
    }

    static func seal(_ fields: RecordSeal.Fields = fields, _ plaintext: Data = hex(plaintextHex)) throws -> Data {
        try RecordSeal.seal(key: key, context: context, fields: fields, plaintext: plaintext,
                            nonce: AES.GCM.Nonce(data: hex(nonceHex)))
    }
}

private func refuses(_ code: String, _ body: () throws -> some Any) {
    #expect(throws: RecordSeal.Failure(rawValue: code)!) { _ = try body() }
}

@Test func recordSealReplaysExactSealedBytesAndExposesOnlyAuthenticatedFields() throws {
    #expect(!SealVector.refused.isEmpty && !SealVector.counters.isEmpty && SealVector.sealedHex.count > 212)
    let sealed = try SealVector.seal()
    #expect(sealed == SealVector.sealed)
    #expect(sealed.prefix(78) == SealVector.hex(SealVector.headerHex))
    let context = SealVector.context
    let aad = Data("abr1\0\(context.account)\0\(context.kind)\0\(context.id)\0".utf8)
    #expect(aad + sealed.prefix(78) == SealVector.hex(SealVector.aadHex))
    let opened = try RecordSeal.open(key: SealVector.key, context: SealVector.context, sealed: sealed)
    #expect(opened.epochID == SealVector.fields.epochID)
    #expect(opened.writer == SealVector.fields.writer)
    #expect(opened.counter == SealVector.counter)
    #expect(opened.predecessor == SealVector.fields.predecessor)
    #expect(opened.nonce == SealVector.hex(SealVector.nonceHex))
    #expect(opened.plaintext == SealVector.hex(SealVector.plaintextHex))
}

@Test(arguments: SealVector.refused)
func recordSealRefusesEveryMovedCorruptedOrMalformedVectorWhole(_ vector: SealVector.Refused) {
    var sealed = [UInt8](SealVector.sealed)
    if let length = vector.length {
        sealed = Array((sealed + [UInt8](repeating: 0, count: max(0, length - sealed.count))).prefix(length))
    }
    if let index = vector.xorByte { sealed[index] ^= 1 }
    var key = [UInt8](SealVector.hex(SealVector.keyHex))
    if let index = vector.xorKeyByte { key[index] ^= 1 }
    var context = SealVector.context
    context.account = vector.account ?? context.account
    context.kind = vector.kind ?? context.kind
    context.id = vector.id ?? context.id
    refuses(vector.code) { try RecordSeal.open(key: SymmetricKey(data: key), context: context, sealed: Data(sealed)) }
}

@Test func recordSealCounterFloorsArePerWriterAllowRereadsAndPredecessorsHashTheWholeObject() throws {
    let writer = SealVector.fields.writer
    let context = SealVector.context
    for vector in SealVector.counters {
        let (name, counter) = (vector.name, vector.counter)
        let counters = [vector.seenWriter ?? SealVector.writer: vector.seen]
        var fields = SealVector.fields
        fields.counter = counter
        let sealed = try SealVector.seal(fields)
        if let code = vector.code {
            refuses(code) {
                try RecordSeal.chainFields(writer: writer, counter: counter, counters: counters,
                                           lastSealed: SealVector.sealed)
            }
            refuses(code) {
                try RecordSeal.open(key: SealVector.key, context: context, sealed: sealed, counters: counters)
            }
        } else {
            let chain = try RecordSeal.chainFields(writer: writer, counter: counter, counters: counters,
                                                   lastSealed: SealVector.sealed)
            #expect(chain.predecessor == SealVector.hex(SealVector.sha256Hex), "\(name)")
            #expect(chain.writer == writer && chain.counter == counter, "\(name)")
            let opened = try RecordSeal.open(key: SealVector.key, context: context, sealed: sealed, counters: counters)
            #expect(opened.counter == counter, "\(name)")
        }
    }
}

@Test func recordSealAuthenticatesBeforeRefusingACounterAndChecksInWindowsOrder() {
    let counters = [SealVector.writer: SealVector.counter + 1]
    var sealed = [UInt8](SealVector.sealed)
    let empty = SymmetricKey(data: Data())
    let opener = { (key: SymmetricKey, id: String, bytes: [UInt8]) in
        try RecordSeal.open(key: key, context: .init(account: SealVector.context.account, kind: SealVector.context.kind, id: id),
                            sealed: Data(bytes), counters: counters)
    }
    refuses("backward-counter") { try opener(SealVector.key, "yours", sealed) }
    sealed[90] ^= 1
    refuses("bad-tag") { try opener(SealVector.key, "yours", sealed) }
    refuses("bad-context") { try opener(empty, "../yours", sealed) }
    sealed[5] = 1
    refuses("bad-format") { try opener(empty, "", sealed) }
    refuses("too-large") { try opener(empty, "", sealed + [UInt8](repeating: 0, count: 65537 - sealed.count)) }
    refuses("too-short") { try opener(empty, "", Array(sealed.prefix(105))) }
}

@Test func recordSealUsesFreshNoncesAndExactSizeBoundariesWithFullUInt64Counters() throws {
    var fields = SealVector.fields
    fields.counter = .max
    let (key, context) = (SealVector.key, SealVector.context)
    let seal = { [fields] (plaintext: Data) in
        try RecordSeal.seal(key: key, context: context, fields: fields, plaintext: plaintext)
    }
    let first = try seal(Data())
    let second = try seal(Data(count: 65430))
    #expect(first.count == 106 && second.count == 65536)
    #expect(first[78 ..< 90] != second[78 ..< 90])
    #expect(try RecordSeal.open(key: key, context: context, sealed: first).plaintext.isEmpty)
    let opened = try RecordSeal.open(key: key, context: context, sealed: second)
    #expect(opened.plaintext.count == 65430 && opened.counter == .max)
    refuses("too-large") { try seal(Data(count: 65431)) }
    #expect(try RecordSeal.chainFields(writer: fields.writer, counter: 0).predecessor == Data(count: 32))
    var invalid = SealVector.sealed
    invalid[0] ^= 1
    refuses("bad-format") { try RecordSeal.chainFields(writer: fields.writer, counter: 0, lastSealed: invalid) }
}

@Test(arguments: [0, 16, 24, 31, 33])
func recordSealKeysCannotSilentlySelectAWeakerAESVariant(_ size: Int) {
    let (key, context, fields) = (SymmetricKey(data: Data(count: size)), SealVector.context, SealVector.fields)
    refuses("bad-key") { try RecordSeal.seal(key: key, context: context, fields: fields, plaintext: Data()) }
    refuses("bad-key") { try RecordSeal.open(key: key, context: context, sealed: SealVector.sealed) }
}

@Test(arguments: [
    ("12\0order", "order", "yours"), ("caf\u{e9}", "order", "yours"), ("", "order", "yours"),
    ("123456789012345678901", "order", "yours"), ("12345", "order\0", "yours"), ("12345", "order", "../yours"),
    ("12345", "order", ""), ("12345", "order", "abcdefghijklmnopqrstuvwxyz0123456"),
].map { RecordSeal.Context(account: $0.0, kind: $0.1, id: $0.2) })
func recordSealContextsCannotCollideAcrossAADSeparators(_ context: RecordSeal.Context) {
    let (key, fields) = (SealVector.key, SealVector.fields)
    refuses("bad-context") { try RecordSeal.seal(key: key, context: context, fields: fields, plaintext: Data()) }
    refuses("bad-context") { try RecordSeal.open(key: key, context: context, sealed: SealVector.sealed) }
}

@Test func recordSealNeverTruncatesMalformedHeaderFields() {
    var epoch = SealVector.fields, writer = SealVector.fields, predecessor = SealVector.fields
    epoch.epochID = Data(count: 15)
    writer.writer = Data(count: 17)
    predecessor.predecessor = Data(count: 31)
    for fields in [epoch, writer, predecessor] {
        refuses("bad-header") { try SealVector.seal(fields, Data()) }
    }
    refuses("bad-header") { try RecordSeal.chainFields(writer: Data(count: 15), counter: 0) }
}
