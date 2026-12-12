@testable import AgentBridgeAppleCore
import CryptoKit
import Foundation
import Testing

// Claim-signing v2 (#5118, docs/design/durable-message-claim-bytes.md, slice 5): the Swift codec
// replays the shared fixture, docs/protocol/vectors/durable-message-claim.json, which C# and the PWA
// replay too. Same bytes and the same refusal category for every claim and frame.

private typealias Codec = DurableMessageClaimBytes
private typealias Edit = (inout [[UInt8]], inout [[UInt8]], inout [[UInt8]]) -> Void

/// The shared fixture and claim parser, also replayed by DurableMessageClaimProofTests.swift.
func fixture() throws -> [String: Any] {
    let root = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
    let data = try Data(contentsOf: root.appendingPathComponent("docs/protocol/vectors/durable-message-claim.json"))
    return try #require(JSONSerialization.jsonObject(with: data) as? [String: Any])
}

private func vector(_ name: String) throws -> [String: Any] {
    let vectors = try #require(fixture()["vectors"] as? [[String: Any]])
    return try #require(vectors.first { $0["name"] as? String == name })
}

func claim(_ json: Any?) throws -> DurableMessageClaimBytes.Claim {
    let c = try #require(json as? [String: Any])
    let b = try #require(c["binding"] as? [String: Any])
    let p = try #require(c["principal"] as? [String: Any])
    #expect(p["identity"] is NSNull)
    func s(_ object: [String: Any], _ key: String) throws -> String {
        try #require(object[key] as? String)
    }
    return try Codec.Claim(
        binding: Codec.Binding(account: s(b, "account"), senderHost: s(b, "senderHost"), senderPrincipal: s(b, "senderPrincipal"), targetHost: s(b, "targetHost"), targetSession: s(b, "targetSession"), targetInstance: s(b, "targetInstance"), request: s(b, "request"), version: #require(b["version"] as? Int)),
        principal: Codec.Principal(machine: s(p, "machine"), add: s(p, "add"), session: s(p, "session"), instance: s(p, "instance"), credential: p["credential"] as? String, agent: s(p, "agent"), launcher: p["launcher"] as? String, kind: s(p, "kind")),
        dataSha256: s(c, "dataSha256"), action: s(c, "action")
    )
}

private func c0() throws -> Codec.Claim {
    try claim(vector("C0")["claim"])
}

private func hex(_ bytes: some Sequence<UInt8>) -> String {
    RelayWire.hex(Data(bytes))
}

private func refusal(_ body: () throws -> Void) -> Codec.Refusal? {
    do { try body() } catch { return error as? Codec.Refusal }
    return nil
}

/// Independent of the codec: a 4-byte big-endian length before each part.
private func framed(_ parts: [[UInt8]]) -> [UInt8] {
    parts.flatMap { [UInt8(truncatingIfNeeded: $0.count >> 24), UInt8(truncatingIfNeeded: $0.count >> 16), UInt8(truncatingIfNeeded: $0.count >> 8), UInt8(truncatingIfNeeded: $0.count)] + $0 }
}

/// The C0 frame's parts, for building frames no valid claim encodes to.
private func c0Frame(_ edit: Edit = { _, _, _ in }) throws -> Data {
    let c = try c0()
    let b = c.binding
    let p = c.principal
    var top = [Codec.admissionDomain, c.dataSha256, c.action].map { Array($0.utf8) }
    var binding = [b.account, b.senderHost, b.senderPrincipal, b.targetHost, b.targetSession, b.targetInstance, b.request, "1"].map { Array($0.utf8) }
    var principal = [Array(p.machine.utf8), Array(p.add.utf8), Array(p.session.utf8), Array(p.instance.utf8), [1] + Array((p.credential ?? "").utf8), Array(p.agent.utf8), [1] + Array((p.launcher ?? "").utf8), Array(p.kind.utf8), [0]]
    edit(&top, &binding, &principal)
    return Data(framed([top[0], framed(binding), framed(principal)] + top.dropFirst()))
}

@Test func everyFixtureClaimEncodesToItsPublishedBytesAndDecodesBack() throws {
    for v in try #require(fixture()["vectors"] as? [[String: Any]]) {
        let name = try #require(v["name"] as? String)
        let expected = try claim(v["claim"])
        let bytes = try Array(Codec.encode(expected))
        #expect(hex(bytes) == v["frame"] as? String, "\(name)")
        #expect(bytes.count == v["frameBytes"] as? Int, "\(name)")
        #expect(hex(SHA256.hash(data: bytes)) == v["sha256"] as? String, "\(name)")
        // Domain part (4 + 41 bytes), then the nested binding and principal frames' lengths.
        let binding = bytes[45 ..< 49].reduce(0) { $0 << 8 | Int($1) }
        #expect(binding == v["bindingFrameBytes"] as? Int, "\(name)")
        #expect(bytes[49 + binding ..< 53 + binding].reduce(0) { $0 << 8 | Int($1) } == v["principalFrameBytes"] as? Int, "\(name)")
        #expect(try Codec.decode(Data(bytes)) == expected, "\(name)")
        if let body = v["body"] as? String {
            #expect(BridgeBase64URL.encode(Data(SHA256.hash(data: Data(body.utf8)))) == expected.dataSha256, "\(name)")
        }
    }
    let authenticated = try #require(fixture()["authenticated"] as? [String: Any])
    let bytes = try Codec.encode(claim(authenticated["claim"]))
    #expect(hex(bytes) == authenticated["frame"] as? String)
    #expect(hex(SHA256.hash(data: bytes)) == authenticated["frameSha256"] as? String)
}

@Test func fixturePinsVersionDomainCeilingAndTheDesignNoteHashes() throws {
    let f = try fixture()
    #expect(f["signingVersion"] as? Int == Codec.signingVersion)
    #expect(f["admissionDomain"] as? String == Codec.admissionDomain)
    #expect(f["maxFrameBytes"] as? Int == Codec.maximumFrameBytes)
    #expect(try vector("max")["frameBytes"] as? Int == 1362)
    #expect(try vector("C0")["sha256"] as? String == "a724eb97f40cc229d6ce645425b169fea798435c171766bf72aca73385873c8a")
    #expect(try vector("C1")["sha256"] as? String == "5346ec2f069c61b5086cb0cf83386eda5cb3aaf76da0a4464d89701fd055d5c4")
}

@Test func punctuationAndTheRequestStayLiteralTextAndTheSessionIsKeptOpaque() throws {
    let c1 = try claim(vector("C1")["claim"])
    let bytes = try Array(Codec.encode(c1))
    let text = hex(bytes)
    #expect(text.contains(hex([0, 0, 0, 7] + Array("s<>&'\"\\".utf8) + [0, 0, 0])))
    #expect(!bytes.contains(UInt8(ascii: "{")))
    // The request is signed as its lowercase spelling, never as a UUID's (mixed-endian) bytes.
    #expect(text.contains(hex([0, 0, 0, 36] + Array("00112233-4455-6677-8899-aabbccddeeff".utf8))))
    #expect(try Array(Codec.decode(Data(bytes)).principal.session.utf8) == Array("s<>&'\"\\".utf8))
}

@Test func absentAndEmptyLaunchMetadataHaveDistinctSignedMarkers() throws {
    let fields: [(WritableKeyPath<Codec.Principal, String?>, Int)] = [(\.credential, 4), (\.launcher, 6)]
    for (field, at) in fields {
        var absent = try c0()
        absent.principal[keyPath: field] = nil
        var empty = try c0()
        empty.principal[keyPath: field] = ""
        let a = try Codec.encode(absent)
        let e = try Codec.encode(empty)
        #expect(try a == c0Frame { _, _, p in p[at] = [0] })
        #expect(try e == c0Frame { _, _, p in p[at] = [1] })
        #expect(a != e)
        #expect(try Codec.decode(a) == absent)
        #expect(try Codec.decode(e) == empty)
    }
}

@Test func aClaimOutsideTheV2BoundsIsRefusedWithItsFixedCategory() throws {
    func session(_ s: String) -> (inout Codec.Claim) -> Void {
        { $0.principal.session = s; $0.binding.senderPrincipal = "agent:\($0.principal.machine)/\(s)" }
    }
    let cases: [(Codec.Refusal, (inout Codec.Claim) -> Void)] = [
        (.binding, { $0.binding.account = "07" }),
        (.binding, { $0.binding.account = String(repeating: "9", count: 21) }),
        (.binding, { $0.binding.account = "" }),
        (.binding, { $0.binding.senderHost = String(repeating: "A", count: 32) }),
        (.binding, { $0.binding.targetHost = String(repeating: "b", count: 31) }),
        (.binding, { $0.binding.senderHost = String(repeating: "a", count: 33) }),
        (.binding, { $0.binding.targetSession = "target session" }),
        (.binding, { $0.binding.targetSession = String(repeating: "t", count: 257) }),
        (.binding, { $0.binding.targetInstance = String(repeating: "i", count: 257) }),
        (.binding, { $0.binding.targetInstance = "incarnation-\u{E9}" }),
        (.binding, { $0.binding.request = "00000000-0000-0000-0000-000000000000" }),
        (.binding, { $0.binding.request = $0.binding.request.uppercased() }),
        (.binding, { $0.binding.request = "{\($0.binding.request)}" }),
        (.binding, { $0.binding.request = String(repeating: "a", count: 4096) }),
        (.binding, { $0.binding.request = String(repeating: "\u{E9}", count: 36) }),
        (.binding, { $0.binding.version = 2 }),
        (.principal, session(String(repeating: "s", count: 129))),
        (.principal, session("sender\tsession")),
        (.principal, session("sender-\u{1F600}")),
        (.principal, { $0.principal.machine = String(repeating: "c", count: 32) }),
        (.principal, { $0.binding.senderPrincipal = "agent:\($0.binding.senderHost)/other" }),
        // Swift's == treats U+037E as ";" (canonical equivalence); the signed bytes differ.
        (.principal, { session("a;b")(&$0); $0.binding.senderPrincipal = "agent:\($0.binding.senderHost)/a\u{37E}b" }),
        (.principal, { $0.principal.add += "=" }),
        (.principal, { $0.principal.add = String(repeating: "A", count: 4096) }),
        (.principal, { $0.principal.instance = BridgeBase64URL.encode(Data(count: 13)) }),
        (.principal, { $0.principal.credential = String(repeating: "A", count: 21) + "B" }),
        (.principal, { $0.principal.agent = String(repeating: "a", count: 65) }),
        (.principal, { $0.principal.launcher = " " }),
        (.principal, { $0.principal.launcher = String(repeating: "l", count: 65) }),
        (.principal, { $0.principal.kind = "script" }),
        (.bodyHash, { $0.dataSha256 = $0.dataSha256.replacingOccurrences(of: "-", with: "+") }),
        (.bodyHash, { $0.dataSha256 = BridgeBase64URL.encode(Data(count: 31)) }),
        (.bodyHash, { $0.dataSha256 = "" }),
        (.action, { $0.action = "session.send" }),
        (.action, { $0.action = "" }),
    ]
    for (index, (expected, mutate)) in cases.enumerated() {
        var c = try c0()
        mutate(&c)
        #expect(refusal { _ = try Codec.encode(c) } == expected, "case \(index)")
    }
}

@Test func aFrameWithAnotherOrderSpellingDomainOrNullMarkerIsRefused() throws {
    let request = Array("00112233-4455-6677-8899-aabbccddeeff".utf8)
    let cases: [(Codec.Refusal, Edit)] = [
        (.signingVersion, { t, _, _ in t[0] = Array("agent-bridge durable message admission v1".utf8) }),
        (.format, { t, _, _ in t.append([]) }),
        (.format, { t, _, _ in t.remove(at: 2) }),
        (.bodyHash, { t, _, _ in t.swapAt(1, 2) }),
        (.binding, { _, b, _ in b.swapAt(0, 1) }),
        (.binding, { _, b, _ in b.append([]) }),
        (.binding, { _, b, _ in b[6] = Array(String(decoding: request, as: UTF8.self).uppercased().utf8) }),
        (.binding, { _, b, _ in b[6] = [123] + request + [125] }),
        (.binding, { _, b, _ in b[7] = Array("01".utf8) }),
        (.binding, { _, b, _ in b[4] = Array("target-".utf8) + [0xC3, 0xA9] }),
        (.binding, { _, b, _ in b[5] = Array("incarnation-".utf8) + [0xFF] }),
        (.principal, { _, _, p in p[8] = Array("0".utf8) }),
        (.principal, { _, _, p in p[8] = [] }),
        (.principal, { _, _, p in p[8] = [0, 0, 0, 0] }),
        (.principal, { _, _, p in p.remove(at: 8) }),
        (.principal, { _, _, p in p[4] = Array(String(repeating: "A", count: 22).utf8) }),
        (.principal, { _, _, p in p[6] = Array("terminal".utf8) }),
        (.principal, { _, _, p in p[4] = [0, 1] }),
        (.principal, { _, _, p in p[6] = [2] }),
        (.principal, { _, _, p in p[6] = [] }),
    ]
    #expect(try hex(c0Frame()) == vector("C0")["frame"] as? String)
    for (index, (expected, edit)) in cases.enumerated() {
        let frame = try c0Frame(edit)
        #expect(refusal { _ = try Codec.decode(frame) } == expected, "case \(index)")
    }
}

@Test func truncatedAppendedOrOversizedFramesAreRefusedBeforeAnyFieldIsRead() throws {
    let bytes = try RelayWire.unhex(#require(vector("C0")["frame"] as? String))
    #expect(refusal { _ = try Codec.decode(bytes.dropLast()) } == .format)
    #expect(refusal { _ = try Codec.decode(bytes + [0]) } == .format)
    #expect(refusal { _ = try Codec.decode(Data(count: 3)) } == .format)
    #expect(refusal { _ = try Codec.decode(Data([0xFF, 0xFF, 0xFF, 0xFF]) + bytes) } == .format)
    // The binding frame's first part (Account) claims more bytes than the binding frame holds.
    var nested = Array(bytes)
    nested.replaceSubrange(49 ..< 53, with: [0xFF, 0xFF, 0xFF, 0xFF])
    #expect(refusal { _ = try Codec.decode(Data(nested)) } == .binding)
    let max = try RelayWire.unhex(#require(vector("max")["frame"] as? String))
    #expect(refusal { _ = try Codec.decode(max + [0]) } == .size)
}
