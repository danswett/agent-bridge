import CryptoKit
import Foundation

/// The account, roster generation and epoch a record key belongs to, as AccountKeyContext.cs: generation
/// and epoch are 32 lowercase hex digits.
public struct AccountKeyContext: Sendable, Equatable {
    public var account: String
    public var generation: String
    public var epoch: String

    public init(account: String, generation: String, epoch: String) {
        (self.account, self.generation, self.epoch) = (account, generation, epoch)
    }
}

/// A record key (account-key.md §3) as AccountKey.DeriveRecordKey: HKDF-SHA256 of the epoch key, salted
/// with the raw epoch id, over F(label, account, generation, kind, id), F prefixing each part's length.
public enum AccountRecordKey {
    /// AccountKeyException's codes: `context`, `record` (kind or id) and `length` (the epoch key).
    public struct Failure: Error, Equatable, Sendable {
        public let code: String
    }

    static func info(_ context: AccountKeyContext, kind: String, id: String) throws -> Data {
        let digit = { (byte: UInt8) -> Bool in (48 ... 57).contains(byte) }
        let hex = { (text: String) -> Bool in
            text.utf8.count == 32
                && text.utf8.allSatisfy { (byte: UInt8) -> Bool in digit(byte) || (97 ... 102).contains(byte) }
        }
        guard (1 ... 20).contains(context.account.utf8.count), context.account.utf8.allSatisfy(digit),
              hex(context.generation), hex(context.epoch) else { throw Failure(code: "context") }
        guard kind == "order" || kind == "marker", (1 ... 32).contains(id.utf8.count),
              id.utf8.allSatisfy({ (byte: UInt8) -> Bool in digit(byte) || (97 ... 122).contains(byte) || byte == 45 })
        else { throw Failure(code: "record") }
        let parts = ["agent-bridge account record key v1", context.account, context.generation, kind, id]
        return parts.reduce(into: Data()) { (out: inout Data, part: String) in
            out += withUnsafeBytes(of: UInt32(part.utf8.count).bigEndian) { Data($0) } + Data(part.utf8)
        }
    }

    public static func derive(epochKey: Data, context: AccountKeyContext, kind: String, id: String) throws
        -> SymmetricKey
    {
        let info = try info(context, kind: kind, id: id)
        guard epochKey.count == 32 else { throw Failure(code: "length") }
        return try HKDF<SHA256>.deriveKey(inputKeyMaterial: SymmetricKey(data: epochKey),
                                          salt: RelayWire.unhex(context.epoch), info: info, outputByteCount: 32)
    }
}

/// This device's next counter and the highest counter seen from each writer (lowercase hex), for one epoch
/// (order-records.md §2), as OrderFloors.cs. Keeping them across launches is the caller's.
public struct OrderFloors: Sendable, Equatable {
    public var epoch: String
    public var next: UInt64 = 1
    public var seen: [String: UInt64] = [:]

    public init(epoch: String) {
        self.epoch = epoch
    }
}

/// OrderSealer.cs (pwa/js/order-roam.js orderSealer): the record's key from the epoch key, and a counter
/// spent before its object exists, so no two share one. The clock (Unix milliseconds) keeps a device whose
/// floors were cleared ahead of what it sealed before. Kind and id are the caller's: Windows and the PWA
/// seal the order record as `p1`, which the spec's table calls `yours`.
public struct OrderSealer {
    public private(set) var floors: OrderFloors
    private let recordKey: SymmetricKey
    private let context: RecordSeal.Context
    private let epochID: Data
    private let writer: Data
    private let me: String
    private let clock: () -> UInt64
    private var lastSealed: Data?

    public init(epochKey: Data, context: AccountKeyContext, kind: String, id: String, deviceID: String,
                floors: OrderFloors, clock: @escaping () -> UInt64 = OrderSealer.unixMilliseconds) throws
    {
        recordKey = try AccountRecordKey.derive(epochKey: epochKey, context: context, kind: kind, id: id)
        self.context = RecordSeal.Context(account: context.account, kind: kind, id: id)
        epochID = try RelayWire.unhex(context.epoch)
        guard let writer = try? RelayWire.unhex(deviceID) else { throw RecordSeal.Failure.badHeader }
        (self.writer, me, self.floors, self.clock) = (writer, deviceID.lowercased(), floors, clock)
    }

    public static func unixMilliseconds() -> UInt64 {
        UInt64(max(0, (Date().timeIntervalSince1970 * 1000).rounded(.down)))
    }

    public mutating func seal(_ text: String) throws -> Data {
        try seal(text, counter: reserve())
    }

    /// Spends this device's next counter in the floors, for the caller to keep durably before
    /// `seal(_:counter:)` encrypts under it (account-key.md §3.1).
    mutating func reserve() -> UInt64 {
        let counter = max(floors.next, (floors.seen[me] ?? 0) &+ 1, clock())
        (floors.next, floors.seen[me]) = (counter &+ 1, counter)
        return counter
    }

    /// Seals under a counter `reserve()` spent.
    mutating func seal(_ text: String, counter: UInt64) throws -> Data {
        let chain = try RecordSeal.chainFields(writer: writer, counter: counter, counters: floors.seen,
                                               lastSealed: lastSealed)
        let fields = RecordSeal.Fields(epochID: epochID, writer: chain.writer, counter: chain.counter,
                                       predecessor: chain.predecessor)
        let body = try RecordSeal.seal(key: recordKey, context: context, fields: fields, plaintext: Data(text.utf8))
        lastSealed = body
        return body
    }

    /// Refuses an older object from a writer, or one of another epoch; raises that writer's floor. Text that
    /// is not UTF-8 is refused as bad-json, after the floor, where OrderSealer.cs throws its decoder's error.
    public mutating func open(_ body: Data) throws -> String {
        let opened = try RecordSeal.open(key: recordKey, context: context, sealed: body, counters: floors.seen)
        guard opened.epochID == epochID else { throw RecordSeal.Failure.epoch }
        let writer = RelayWire.hex(opened.writer)
        if floors.seen[writer] ?? 0 < opened.counter { floors.seen[writer] = opened.counter }
        lastSealed = body
        guard let text = String(validating: opened.plaintext, as: UTF8.self) else {
            throw OrderRecordError(code: "bad-json")
        }
        return text
    }
}
