import Foundation

/// Claim-signing version 2 (#5118, docs/design/durable-message-claim-bytes.md): the one byte spelling
/// of a durable message claim, byte-identical to AgentBridge.AgentEnvelope.DurableMessageClaimBytes
/// and pwa/js/durable-message-claim-bytes.js. Five big-endian length-prefixed parts: the admission-v2
/// domain, the eight-part Binding frame, the nine-part Principal frame, DataSha256 and Action. Each
/// field has one ASCII spelling and a bound; anything else is a fixed refusal, never bytes for a
/// partial claim.
public enum DurableMessageClaimBytes {
    public static let signingVersion = 2
    public static let admissionDomain = "agent-bridge durable message admission v2"
    /// The largest frame the field bounds allow once SenderPrincipal is derived from Machine/Session.
    public static let maximumFrameBytes = 1362

    /// The fixed refusal categories, spelled as the other clients spell them.
    public enum Refusal: String, Error, Sendable {
        case binding, principal, bodyHash = "body-hash", action, size, format, signingVersion = "signing-version"
    }

    public struct Binding: Equatable, Sendable {
        public var account: String
        public var senderHost: String
        public var senderPrincipal: String
        public var targetHost: String
        public var targetSession: String
        public var targetInstance: String
        /// The lowercase hyphenated spelling, signed as text rather than as UUID bytes.
        public var request: String
        public var version: Int

        public init(account: String, senderHost: String, senderPrincipal: String, targetHost: String, targetSession: String, targetInstance: String, request: String, version: Int) {
            self.account = account
            self.senderHost = senderHost
            self.senderPrincipal = senderPrincipal
            self.targetHost = targetHost
            self.targetSession = targetSession
            self.targetInstance = targetInstance
            self.request = request
            self.version = version
        }
    }

    /// Identity is always null under v2, so it is not modeled; its signed slot is the final [0] part.
    public struct Principal: Equatable, Sendable {
        public var machine: String
        public var add: String
        public var session: String
        public var instance: String
        public var credential: String?
        public var agent: String
        public var launcher: String?
        public var kind: String

        public init(machine: String, add: String, session: String, instance: String, credential: String?, agent: String, launcher: String?, kind: String) {
            self.machine = machine
            self.add = add
            self.session = session
            self.instance = instance
            self.credential = credential
            self.agent = agent
            self.launcher = launcher
            self.kind = kind
        }
    }

    public struct Claim: Equatable, Sendable {
        public var binding: Binding
        public var principal: Principal
        public var dataSha256: String
        public var action: String

        public init(binding: Binding, principal: Principal, dataSha256: String, action: String) {
            self.binding = binding
            self.principal = principal
            self.dataSha256 = dataSha256
            self.action = action
        }
    }

    public static func encode(_ claim: Claim) throws -> Data {
        try check(claim)
        let b = claim.binding
        let p = claim.principal
        let frame = framed([
            Array(admissionDomain.utf8),
            framed([b.account, b.senderHost, b.senderPrincipal, b.targetHost, b.targetSession, b.targetInstance, b.request, "1"].map { Array($0.utf8) }),
            framed([Array(p.machine.utf8), Array(p.add.utf8), Array(p.session.utf8), Array(p.instance.utf8), marked(p.credential), Array(p.agent.utf8), marked(p.launcher), Array(p.kind.utf8), [0]]),
            Array(claim.dataSha256.utf8),
            Array(claim.action.utf8),
        ])
        guard frame.count <= maximumFrameBytes else { throw Refusal.size }
        return Data(frame)
    }

    public static func decode(_ frame: Data) throws -> Claim {
        guard frame.count <= maximumFrameBytes else { throw Refusal.size }
        let top = try parts(Array(frame), 5, .format)
        guard top[0] == Array(admissionDomain.utf8) else { throw Refusal.signingVersion }
        let b = try parts(top[1], 8, .binding).map(latin1)
        let p = try parts(top[2], 9, .principal)
        // A UUID parser would also take uppercase or braces; only the lowercase hyphenated spelling is v2.
        guard spelled(b[6]), same(b[7], "1") else { throw Refusal.binding }
        guard p[8] == [0] else { throw Refusal.principal }
        let claim = try Claim(
            binding: Binding(account: b[0], senderHost: b[1], senderPrincipal: b[2], targetHost: b[3], targetSession: b[4], targetInstance: b[5], request: b[6], version: 1),
            principal: Principal(machine: latin1(p[0]), add: latin1(p[1]), session: latin1(p[2]), instance: latin1(p[3]), credential: unmarked(p[4]), agent: latin1(p[5]), launcher: unmarked(p[6]), kind: latin1(p[7])),
            dataSha256: latin1(top[3]),
            action: latin1(top[4])
        )
        try check(claim)
        return claim
    }

    private static func check(_ claim: Claim) throws {
        let b = claim.binding
        let p = claim.principal
        guard account(b.account), id(b.senderHost), id(b.targetHost), text(b.targetSession, 256), text(b.targetInstance, 256), spelled(b.request), nonNil(b.request), b.version == 1 else { throw Refusal.binding }
        let credential = p.credential ?? ""
        let launcher = p.launcher ?? ""
        guard same(p.machine, b.senderHost), base64(p.add, 32), text(p.session, 128), base64(p.instance, 12), credential.isEmpty || base64(credential, 16), text(p.agent, 64), launcher.isEmpty || text(launcher, 64), same(p.kind, "agent"), same(b.senderPrincipal, "agent:\(p.machine)/\(p.session)") else { throw Refusal.principal }
        guard base64(claim.dataSha256, 32) else { throw Refusal.bodyHash }
        guard same(claim.action, "session.reply") else { throw Refusal.action }
    }

    /// Exactly `count` length-prefixed parts filling the frame; each length is checked against the
    /// bytes actually left before anything is copied.
    private static func parts(_ frame: [UInt8], _ count: Int, _ refusal: Refusal) throws -> [[UInt8]] {
        var rest = frame[...]
        var result: [[UInt8]] = []
        for _ in 0 ..< count {
            guard rest.count >= 4 else { throw refusal }
            let length = rest.prefix(4).reduce(0) { $0 << 8 | Int($1) }
            guard length <= rest.count - 4 else { throw refusal }
            result.append(Array(rest.dropFirst(4).prefix(length)))
            rest = rest.dropFirst(4 + length)
        }
        guard rest.isEmpty else { throw refusal }
        return result
    }

    private static func framed(_ parts: [[UInt8]]) -> [UInt8] {
        parts.flatMap { part in [24, 16, 8, 0].map { UInt8(truncatingIfNeeded: part.count >> $0) } + part }
    }

    private static func marked(_ text: String?) -> [UInt8] {
        text.map { [1] + Array($0.utf8) } ?? [0]
    }

    private static func unmarked(_ part: [UInt8]) throws -> String? {
        if part == [0] {
            return nil
        }
        guard part.first == 1 else { throw Refusal.principal }
        return latin1(Array(part.dropFirst()))
    }

    /// Byte for scalar, so a non-ASCII byte becomes a character the field checks refuse rather than
    /// a replacement character.
    private static func latin1(_ bytes: [UInt8]) -> String {
        var text = ""
        text.unicodeScalars.append(contentsOf: bytes.map { Unicode.Scalar($0) })
        return text
    }

    /// Byte comparison: Swift's String == is canonical equivalence (U+037E equals ";"), the signed bytes are not.
    private static func same(_ a: String, _ b: String) -> Bool {
        a.utf8.elementsEqual(b.utf8)
    }

    /// Printable non-space ASCII (33-126) only, so each character is exactly one signed byte.
    private static func text(_ value: String, _ max: Int) -> Bool {
        (1 ... max).contains(value.utf8.count) && value.utf8.allSatisfy { (33 ... 126).contains($0) }
    }

    private static func account(_ value: String) -> Bool {
        (1 ... 20).contains(value.utf8.count) && value.utf8.allSatisfy { (48 ... 57).contains($0) } && (value.utf8.count == 1 || value.utf8.first != 48)
    }

    private static func hex(_ byte: UInt8) -> Bool {
        (48 ... 57).contains(byte) || (97 ... 102).contains(byte)
    }

    /// 32 lowercase hex characters: a device id.
    private static func id(_ value: String) -> Bool {
        value.utf8.count == 32 && value.utf8.allSatisfy(hex)
    }

    private static func spelled(_ request: String) -> Bool {
        guard request.utf8.count == 36 else { return false }
        let bytes = Array(request.utf8)
        return bytes.indices.allSatisfy { [8, 13, 18, 23].contains($0) ? bytes[$0] == 45 : hex(bytes[$0]) }
    }

    private static func nonNil(_ request: String) -> Bool {
        request.utf8.contains { $0 != 45 && $0 != 48 }
    }

    /// The exact unpadded length is checked first, so an oversized value is refused before decoding.
    private static func base64(_ value: String, _ bytes: Int) -> Bool {
        value.utf8.count == (bytes * 4 + 2) / 3 && BridgeBase64URL.decode(value)?.count == bytes
    }
}
