import CryptoKit
import Foundation

/// What the host escaped in an approval (#803, v1-sessions.md "Escaped approvals"). One that
/// cannot be read, or whose marks do not each cover exactly one escape, is held at the machine
/// for Approve: never read as nothing escaped, which would offer the one-tap Approve it replaces.
public struct BridgeEscaped: Sendable, Equatable {
    public enum Approve: String, Sendable { case confirm, machine, tooMany }
    /// How Approve is given on this device: the sheet, not this device's, too many to mark, or only at the machine.
    public enum Mode: Sendable, Equatable { case confirm, device, many, machine }
    public struct Mark: Sendable, Equatable {
        public let start: Int
        public let length: Int
    }

    public static let capability = "sessions.approveEscaped"
    public let shown: String?
    public let marks: [Mark]
    public let approve: Approve

    static let held = Self(shown: nil, marks: [], approve: .machine)

    /// nil when the host escaped nothing; held when anything about it is not as the host writes it.
    static func read(_ json: JSONValue?, message: String) -> Self? {
        guard let json, json != .null else { return nil }
        guard let shown = json["shown"]?.string, shown.utf8.count == 64,
              shown.utf8.allSatisfy({ (48 ... 57).contains($0) || (97 ... 102).contains($0) }),
              let marks = Self.marks(json["marks"]), let approve = Approve(rawValue: json["approve"]?.string ?? "") else { return held }
        let escaped = Self(shown: shown, marks: marks, approve: approve)
        return escaped.exact(in: message) ? escaped : held
    }

    /// The host's `[start, length]` pairs, or nil when any is not two whole numbers with a length.
    static func marks(_ json: JSONValue?) -> [Mark]? {
        guard let rawMarks = json?.array else { return nil }
        var marks: [Mark] = []
        for raw in rawMarks {
            guard let pair = raw.array, pair.count == 2, let start = whole(pair[0]), let length = whole(pair[1]), length > 0 else { return nil }
            marks.append(Mark(start: start, length: length))
        }
        return marks
    }

    private static func whole(_ value: JSONValue) -> Int? {
        guard let number = value.number, number.rounded(.towardZero) == number, number >= 0, number <= 9_007_199_254_740_991 else { return nil }
        return Int(number)
    }

    /// Every mark lies in the message (UTF-16, as the host counts), in order, apart, and covers one escape and nothing beside it.
    func exact(in message: String) -> Bool { Self.exact(marks, in: message) }

    static func exact(_ marks: [Mark], in message: String) -> Bool {
        let text = Array(message.utf16)
        var at = 0
        for mark in marks {
            guard mark.start >= at, mark.start <= text.count, mark.length <= text.count - mark.start,
                  Self.escapeValue(String(decoding: text[mark.start ..< mark.start + mark.length], as: UTF16.self)) != nil else { return false }
            at = mark.start + mark.length
        }
        return true
    }

    /// The value of one escape exactly as the host writes it: \u and four upper-case hex digits, or \u{} of five or six.
    static func escapeValue(_ token: String) -> UInt32? {
        let bytes = Array(token.utf8)
        let upperHex = { (byte: UInt8) in (48 ... 57).contains(byte) || (65 ... 70).contains(byte) }
        guard bytes.count >= 6, bytes[0] == 92, bytes[1] == 117 else { return nil }
        let digits: ArraySlice<UInt8>
        if bytes[2] == 123 {
            guard (9 ... 10).contains(bytes.count), bytes.last == 125 else { return nil }
            digits = bytes[3 ..< bytes.count - 1]
        } else {
            guard bytes.count == 6 else { return nil }
            digits = bytes[2...]
        }
        guard digits.allSatisfy(upperHex) else { return nil }
        return UInt32(String(decoding: digits, as: UTF8.self), radix: 16)
    }

    /// The warning's sentences, each only where it applies (ui.md §6.4). Bidi controls are hidden and reorder, so count for both.
    func warnings(in message: String) -> [String] {
        let text = Array(message.utf16)
        var hidden = false
        var rightToLeft = false
        for mark in marks {
            guard let value = Self.escapeValue(String(decoding: text[mark.start ..< mark.start + mark.length], as: UTF16.self)) else { continue }
            if let scalar = Unicode.Scalar(value) {
                // The host escapes a combining mark only when it has no visible base, so an escaped mark is never drawn either.
                let mark = switch scalar.properties.generalCategory {
                case .nonspacingMark, .spacingMark, .enclosingMark: true
                default: false
                }
                hidden = hidden || mark || ApprovalPresentation.hidden(scalar)
            } else {
                hidden = true
            }
            switch value {
            case 0x590 ... 0x8FF, 0xFB1D ... 0xFDFF, 0xFE70 ... 0xFEFF, 0x10800 ... 0x10FFF, 0x1E800 ... 0x1EFFF,
                 0x202A ... 0x202E, 0x2066 ... 0x2069, 0x200F, 0x061C: rightToLeft = true
            default: break
            }
        }
        return (hidden ? [#"Boxed codes like \u000D are characters that run but aren't drawn."#] : [])
            + (rightToLeft ? [#"Boxed codes like \u202E and right-to-left letters can reorder what you see."#] : [])
            + ["Approving runs everything below, boxed characters included."]
    }

    /// SHA-256, lower-case hex, of the message's UTF-8 as this device has it.
    public static func digest(_ message: String) -> String {
        SHA256.hash(data: Data(message.utf8)).map { String(format: "%02x", $0) }.joined()
    }
}
