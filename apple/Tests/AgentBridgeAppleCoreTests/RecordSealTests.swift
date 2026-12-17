@testable import AgentBridgeAppleCore
import CryptoKit
import Foundation
import Testing

/// Verbatim from docs/protocol/vectors/order-records.json "sealed" (test key and nonce only), replayed
/// case for case like tests/AgentBridge.App.Tests/RecordSealTests.cs and pwa/test/unit/record-seal.test.mjs.
enum SealVector {
    static let keyHex = "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f"
    static let context = RecordSeal.Context(account: "12345", kind: "order", id: "yours")
    static let epochID = "00112233445566778899aabbccddeeff"
    static let writer = "0123456789abcdef0123456789abcdef"
    static let counter: UInt64 = 9_007_199_254_740_993
    static let predecessor = String(repeating: "0", count: 64)
    static let nonceHex = "000102030405060708090a0b"
    static let plaintextHex = """
    7b2264223a5b223031323334353637383961626364656630313233343536373839616263646566222c22666666666666666666666666\
    6666666666666666666666666666666666666666225d2c2267223a7b2231313131313131312d313131312d343131312d383131312d31\
    3131313131313131313131223a5b352c302c22576f726b225d7d2c2268223a5b22616161616161616161616161616161616161616161\
    6161616161616161616161222c2264656d6f225d2c226d223a7b22305c6e7331223a5b362c302c2231313131313131312d313131312d\
    343131312d383131312d313131313131313131313131225d2c22315c6e7339223a5b382c312c6e756c6c5d7d2c2272223a7b22305c6e\
    7331223a5b332c302c226130222c315d2c22305c6e7332223a5b342c312c226230222c305d2c22315c6e7339223a5b322c312c226d22\
    2c305d7d2c2276223a312c2278223a7b2267223a7b7d2c226d223a7b7d2c2272223a7b22305c6e7333223a5b372c312c32303430305d\
    7d7d7d
    """
    static let headerHex = """
    41425352010000112233445566778899aabbccddeeff0123456789abcdef0123456789abcdef0020000000000001000000000000000000\
    0000000000000000000000000000000000000000000000
    """
    static let aadHex = """
    61627231003132333435006f7264657200796f7572730041425352010000112233445566778899aabbccddeeff0123456789abcdef0123\
    456789abcdef00200000000000010000000000000000000000000000000000000000000000000000000000000000
    """
    static let sealedHex = """
    41425352010000112233445566778899aabbccddeeff0123456789abcdef0123456789abcdef0020000000000001000000000000000000\
    0000000000000000000000000000000000000000000000000102030405060708090a0b3c20b239ffbee02bbc73a4bf84df4f55bab7e557\
    941e394c0955d6b1285f378a3871cc9fcba474ba5886198beee14e5e883f06eb3cb0c5bc59f14c7f7e859388965aa01cb5b740077a3288\
    33c3ad69ca02f1eb5347526259ccccafe149c188bce6cc68d7956cf02baf2d13837944104e8b56539ad2f414b877a462e1b2ca4c59d420\
    6be4e9aae77160c372fa1fbb2da3579582545470f22bed3e89169bb3888ff2f6ff74889ead1fc602bc9bbea2aa99f9aba74da9f65f9e08\
    fdfabc53f5eb9d607da8c056ebfaf91b74e2d78b70e8b5d04fd5470c318bdc45a0abf66c70becb720ee59ed71132146376893984205e0c\
    84b18829f343b0872d305f5fbab02cf478bdafedb1f83a1c4da45037eb43493bf88e91feacbbad8d101f4f7d3ba99669315fb03b88e7f4\
    4ca6100b7628f790f1b4fa06726ba59379eb083f2ccc0f69d8e5b71208a75025948fc20d0267e23140eb38edffbe73a73232de5444e093\
    72842403dbaba76e09e910f3ca50a4975873b3d12e55dcc134f1afb849a1a1d3321e76d9007e21bcb3bda9dcdb1d9c
    """
    static let sha256Hex = "9f0296baa9c730fd38586e1cb1eb66239f624e8233acc4fe2128067e85b5f5fb"

    struct Refused: Sendable, CustomTestStringConvertible {
        var name: String, code: String
        var account: String?, kind: String?, id: String?
        var xorByte: Int?, xorKeyByte: Int?, length: Int?
        var testDescription: String {
            name
        }
    }

    static let refused: [Refused] = [
        .init(name: "another account", code: "bad-tag", account: "12346"),
        .init(name: "another record", code: "bad-tag", id: "o-0123456789abcdef"),
        .init(name: "another kind", code: "bad-tag", kind: "marker"),
        .init(name: "epoch", code: "bad-tag", xorByte: 6),
        .init(name: "writer", code: "bad-tag", xorByte: 22),
        .init(name: "counter", code: "bad-tag", xorByte: 38),
        .init(name: "predecessor", code: "bad-tag", xorByte: 46),
        .init(name: "nonce", code: "bad-tag", xorByte: 78),
        .init(name: "ciphertext", code: "bad-tag", xorByte: 90),
        .init(name: "tag", code: "bad-tag", xorByte: 486),
        .init(name: "another key", code: "bad-tag", xorKeyByte: 0),
        .init(name: "over 65536", code: "too-large", length: 65537),
        .init(name: "under 106", code: "too-short", length: 105),
        .init(name: "wrong magic", code: "bad-format", xorByte: 0),
        .init(name: "another format", code: "bad-format", xorByte: 4),
        .init(name: "nonzero reserved byte", code: "bad-format", xorByte: 5),
    ]

    struct Counter: Sendable {
        var name: String, seen: UInt64, counter: UInt64, code: String?, seenWriter: String?
    }

    static let counters: [Counter] = [
        .init(name: "backward for this writer", seen: 9_007_199_254_740_993, counter: 9_007_199_254_740_992,
              code: "backward-counter", seenWriter: nil),
        .init(name: "same counter on reread", seen: 9_007_199_254_740_993, counter: 9_007_199_254_740_993,
              code: nil, seenWriter: nil),
        .init(name: "forward", seen: 9_007_199_254_740_993, counter: 9_007_199_254_740_994, code: nil, seenWriter: nil),
        .init(name: "another writer has its own floor", seen: 9_007_199_254_740_993, counter: 0, code: nil,
              seenWriter: "ffffffffffffffffffffffffffffffff"),
    ]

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
    let sealed = try SealVector.seal()
    #expect(sealed == SealVector.sealed)
    #expect(sealed.prefix(78) == SealVector.hex(SealVector.headerHex))
    #expect(Data("abr1\012345\0order\0yours\0".utf8) + sealed.prefix(78) == SealVector.hex(SealVector.aadHex))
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
        try RecordSeal.open(key: key, context: .init(account: "12345", kind: "order", id: id),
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
