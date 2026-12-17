import CryptoKit
import Foundation

/// The sealed account record of docs/protocol/order-records.md §2, byte for byte
/// src/AgentBridge.App.Core/RecordSeal.cs and pwa/js/record-seal.js. Envelope only: callers
/// validate the plaintext and roster/epoch admission, and retain the authenticated counter floors.
public enum RecordSeal {
    public static let maximumSize = 65536
    public static let overhead = 106
    static let headerSize = 78
    static let format: [UInt8] = Array("ABSR".utf8) + [1, 0]
    static let kinds: Set<String> = ["order", "marker", "keywrap", "manifest", "fleet"]

    /// The refusal codes of RecordSeal.cs, so the shared vectors name the same failures.
    public enum Failure: String, Error, Sendable {
        case tooLarge = "too-large", tooShort = "too-short", badFormat = "bad-format"
        case badContext = "bad-context", badHeader = "bad-header", badKey = "bad-key"
        case badTag = "bad-tag", backwardCounter = "backward-counter"
        /// OrderSealer's: an authenticated object sealed under another epoch id than its key's.
        case epoch
    }

    /// The record's relay name: a decimal account, a known kind and a `[a-z0-9-]` id of at most 32.
    public struct Context: Sendable, Equatable {
        public var account: String
        public var kind: String
        public var id: String

        public init(account: String, kind: String, id: String) {
            (self.account, self.kind, self.id) = (account, kind, id)
        }
    }

    public struct Fields: Sendable, Equatable {
        public var epochID: Data
        public var writer: Data
        public var counter: UInt64
        public var predecessor: Data

        public init(epochID: Data, writer: Data, counter: UInt64, predecessor: Data) {
            (self.epochID, self.writer, self.counter, self.predecessor) = (epochID, writer, counter, predecessor)
        }
    }

    public struct Chain: Sendable, Equatable {
        public let writer: Data
        public let counter: UInt64
        public let predecessor: Data
    }

    public struct Opened: Sendable, Equatable {
        public let epochID: Data
        public let writer: Data
        public let counter: UInt64
        public let predecessor: Data
        public let nonce: Data
        public let plaintext: Data
    }

    /// The writer, counter and predecessor of the next seal. `counters` maps lowercase writer hex to the
    /// highest authenticated counter for this record and epoch; an equal counter is a reread.
    public static func chainFields(writer: Data, counter: UInt64, counters: [String: UInt64] = [:],
                                   lastSealed: Data? = nil) throws -> Chain
    {
        let writer = try fixed(writer, 16)
        try checkCounter(writer, counter, counters)
        let predecessor = try lastSealed.map { try Data(SHA256.hash(data: objectBytes($0))) } ?? Data(count: 32)
        return Chain(writer: Data(writer), counter: counter, predecessor: predecessor)
    }

    public static func seal(key: SymmetricKey, context: Context, fields: Fields, plaintext: Data) throws -> Data {
        try seal(key: key, context: context, fields: fields, plaintext: plaintext, nonce: AES.GCM.Nonce())
    }

    /// Internal like RecordSeal.cs's fillNonce: a fixed nonce is for contract vectors only.
    static func seal(key: SymmetricKey, context: Context, fields: Fields, plaintext: Data,
                     nonce: AES.GCM.Nonce) throws -> Data
    {
        guard plaintext.count <= maximumSize - overhead else { throw Failure.tooLarge }
        var header = format
        header += try fixed(fields.epochID, 16) + fixed(fields.writer, 16)
        header += withUnsafeBytes(of: fields.counter.bigEndian) { Array($0) }
        header += try fixed(fields.predecessor, 32)
        let aad = try additionalData(context, header)
        let box = try AES.GCM.seal(plaintext, using: checked(key), nonce: nonce, authenticating: aad)
        return Data(header) + nonce.withUnsafeBytes { Data($0) } + box.ciphertext + box.tag
    }

    /// Authenticates the envelope against its name, then refuses a counter below the writer's floor.
    public static func open(key: SymmetricKey, context: Context, sealed: Data,
                            counters: [String: UInt64] = [:]) throws -> Opened
    {
        let bytes = try objectBytes(sealed)
        let aad = try additionalData(context, Array(bytes[..<headerSize]))
        let key = try checked(key)
        let end = bytes.count - 16
        var plaintext: Data
        do {
            let box = try AES.GCM.SealedBox(nonce: AES.GCM.Nonce(data: bytes[78 ..< 90]),
                                            ciphertext: bytes[90 ..< end], tag: bytes[end...])
            plaintext = try AES.GCM.open(box, using: key, authenticating: aad)
        } catch {
            // Any refusal to open, not only CryptoKitError.authenticationFailure, is the record's bad tag.
            throw Failure.badTag
        }
        let writer = Array(bytes[22 ..< 38])
        let counter = bytes[38 ..< 46].reduce(UInt64(0)) { $0 << 8 | UInt64($1) }
        do {
            try checkCounter(writer, counter, counters)
        } catch {
            plaintext.resetBytes(in: plaintext.startIndex ..< plaintext.endIndex)
            throw error
        }
        return Opened(epochID: Data(bytes[6 ..< 22]), writer: Data(writer), counter: counter,
                      predecessor: Data(bytes[46 ..< 78]), nonce: Data(bytes[78 ..< 90]), plaintext: plaintext)
    }

    private static func fixed(_ data: Data, _ length: Int) throws -> [UInt8] {
        guard data.count == length else { throw Failure.badHeader }
        return Array(data)
    }

    private static func checked(_ key: SymmetricKey) throws -> SymmetricKey {
        guard key.bitCount == 256 else { throw Failure.badKey }
        return key
    }

    private static func objectBytes(_ sealed: Data) throws -> [UInt8] {
        guard sealed.count <= maximumSize else { throw Failure.tooLarge }
        guard sealed.count >= overhead else { throw Failure.tooShort }
        let bytes = Array(sealed)
        guard bytes.starts(with: format) else { throw Failure.badFormat }
        return bytes
    }

    private static func checkCounter(_ writer: [UInt8], _ counter: UInt64, _ counters: [String: UInt64]) throws {
        if let floor = counters[RelayWire.hex(Data(writer))], counter < floor { throw Failure.backwardCounter }
    }

    /// `"abr1" 00 <account> 00 <kind> 00 <id> 00` then header bytes 0-77 (order-records.md §2).
    private static func additionalData(_ context: Context, _ header: [UInt8]) throws -> Data {
        let digit = { (byte: UInt8) in (48 ... 57).contains(byte) }
        let idByte = { (byte: UInt8) in digit(byte) || (97 ... 122).contains(byte) || byte == 45 }
        guard (1 ... 20).contains(context.account.utf8.count), context.account.utf8.allSatisfy(digit),
              kinds.contains(context.kind),
              (1 ... 32).contains(context.id.utf8.count), context.id.utf8.allSatisfy(idByte)
        else { throw Failure.badContext }
        return Data("abr1\0\(context.account)\0\(context.kind)\0\(context.id)\0".utf8) + header[..<headerSize]
    }
}
