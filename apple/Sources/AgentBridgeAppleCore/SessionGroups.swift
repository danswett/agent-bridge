import Foundation

/// A group the person made (#767): listed between Pinned and the ungrouped sessions.
public struct SessionGroup: Sendable, Equatable {
    public let id: String
    public let name: String
}

/// Why a group edit was refused. A refused edit writes nothing.
public enum SessionGroupError: Error, Equatable {
    /// Blank, or over 40 characters once trimmed.
    case nameLength
    /// Another group's name ignoring case, or a section's: Pinned, Sessions or Ended.
    case nameTaken
    /// 32 groups are kept at most.
    case tooManyGroups
    case noSuchGroup
    case emptyKey
    /// A register counter is already 2^53-1, the most a stored record holds.
    case counterExhausted
}

/// One register, as src/AgentBridge.App.Core/SessionGroups.cs and pwa/js/session-order.js write it:
/// {value, counter, deviceTag}, or {tombstone: true, day, counter, deviceTag} with no value. A row
/// taken out of its group is a null value, not a tombstone.
struct GroupRegister: Equatable {
    var value: String?
    var counter: Int64
    var deviceTag: String
    var tombstone = false
    /// The UTC day a tombstone was written (docs/protocol/order-records.md), to age it.
    var day: Int64?
    /// A row register's pin (OrderMerge.cs), which travels with its fractional key.
    var pinned = false

    init(value: String?, counter: Int64, deviceTag: String, tombstone: Bool = false, day: Int64? = nil,
         pinned: Bool = false)
    {
        (self.value, self.counter, self.deviceTag) = (value, counter, deviceTag)
        (self.tombstone, self.day, self.pinned) = (tombstone, day, pinned)
    }

    /// A register read back, or nil when it isn't one: a whole counter from 0 to 2^53-1 and a
    /// device tag of hex bytes, lowercased.
    init?(_ json: JSONValue) {
        guard let counter = Self.whole(json["counter"]), let tag = json["deviceTag"]?.string,
              !tag.isEmpty, tag.count.isMultiple(of: 2), tag.allSatisfy({ $0.isASCII && $0.isHexDigit })
        else { return nil }
        tombstone = json["tombstone"] == .bool(true)
        value = tombstone ? nil : json["value"]?.string
        day = tombstone ? Self.whole(json["day"]) : nil
        (self.counter, deviceTag) = (counter, tag.lowercased())
    }

    static let maxCounter: Int64 = 9_007_199_254_740_991

    private static func whole(_ json: JSONValue?) -> Int64? {
        guard case let .number(number)? = json, number >= 0, number <= Double(maxCounter),
              number.rounded() == number else { return nil }
        return Int64(number)
    }

    var json: String {
        let head = tombstone ? #""tombstone":true"# + (day.map { #","day":\#($0)"# } ?? "")
            : #""value":"# + (value.map(OrderJSON.quote) ?? "null")
        return #"{\#(head),"counter":\#(counter),"deviceTag":\#(OrderJSON.quote(deviceTag))}"#
    }
}

/// Registers by key, in the order their keys were first written, as a JavaScript object keeps
/// them: groups are listed in that order.
struct RegisterMap: Equatable {
    private(set) var keys: [String] = []
    private var values: [String: GroupRegister] = [:]

    subscript(key: String) -> GroupRegister? {
        get { values[key] }
        set {
            if newValue == nil {
                keys.removeAll { $0 == key }
            } else if values[key] == nil {
                keys.append(key)
            }
            values[key] = newValue
        }
    }

    var registers: [GroupRegister] {
        keys.compactMap { values[$0] }
    }

    /// The registers of a stored map. order: the record's text, whose key order the parsed map
    /// loses; keys are put back in it, or sorted when nil.
    init(_ json: JSONValue?, order text: String? = nil) {
        guard case let .object(map)? = json else { return }
        var at: [String: String.Index] = [:]
        if let text {
            for key in map.keys {
                at[key] = Self.position(of: key, in: text)
            }
        }
        let end = text?.endIndex ?? "".endIndex
        for key in map.keys.sorted(by: { (at[$0] ?? end, $0) < (at[$1] ?? end, $1) }) {
            self[key] = map[key].flatMap(GroupRegister.init)
        }
    }

    init() {}

    /// Where a key is written in a record's text, JSON whitespace allowed before its colon; the
    /// end when it isn't.
    private static func position(of key: String, in text: String) -> String.Index {
        let quoted = OrderJSON.quote(key)
        var from = text.startIndex
        while let found = text.range(of: quoted, range: from ..< text.endIndex) {
            if text[found.upperBound...].drop(while: { " \t\n\r".contains($0) }).first == ":" {
                return found.lowerBound
            }
            from = found.upperBound
        }
        return text.endIndex
    }

    var json: String {
        "{" + keys.compactMap { key in values[key].map { OrderJSON.quote(key) + ":" + $0.json } }
            .joined(separator: ",") + "}"
    }
}

enum OrderJSON {
    static func quote(_ text: String) -> String {
        let encoder = JSONEncoder()
        encoder.outputFormatting = .withoutEscapingSlashes
        return (try? encoder.encode(text)).map { String(decoding: $0, as: UTF8.self) } ?? #""""#
    }
}
