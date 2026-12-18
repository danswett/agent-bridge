import Foundation

/// OrderMerge.cs's merge form: registers by "host\nsession", or id for groups; a row's value is its key.
struct OrderState: Equatable {
    var rows: [String: GroupRegister] = [:], membership: [String: GroupRegister] = [:]
    var groups: [String: GroupRegister] = [:]
}

struct OrderRecordError: Error, Equatable {
    let code: String
}

/// The order record plaintext (order-records.md) as OrderRecord.cs, and its merge as OrderMerge.cs.
enum OrderRecord {
    /// OrderTransport.Id on Windows and the PWA's; the spec's table says `yours`.
    static let id = "p1"
    static let maxPlaintextBytes = RecordSeal.maximumSize - RecordSeal.overhead
    private static var maps: [(String, WritableKeyPath<OrderState, [String: GroupRegister]>)] {
        [("r", \.rows), ("m", \.membership), ("g", \.groups)]
    }

    static func ordinal(_ a: String, _ b: String) -> Bool { a.utf16.lexicographicallyPrecedes(b.utf16) }
    static func refuse(_ code: String) -> OrderRecordError { OrderRecordError(code: code) }
    /// Reads a record into its merge form, refusing it with ParseOrder's code in ParseOrder's order. Without limits,
    /// this device's own rows store: no size or count limit, which only a record written to the hub must keep.
    static func parse(_ text: String, limits: Bool = true) throws -> OrderState {
        guard !limits || text.utf8.count <= maxPlaintextBytes else { throw refuse("too-large") }
        var reader = JSONReader(units: Array(text.utf16))
        let rec = try reader.document()
        guard reader.canonical else { throw refuse("not-canonical") }
        try fields(rec, ["d", "g", "h", "m", "r", "v", "x"])
        guard rec["v"]?.number == 1 else { throw refuse("bad-version") }
        let devices = try table(rec["d"]) { $0.utf8.count == 32 && $0.utf8.allSatisfy(isHex) }
        let hosts = try table(rec["h"]) { $0.unicodeScalars.count <= 64 && !badText($0) }
        guard ["g", "m", "r"].allSatisfy({ rec[$0]?.pairs != nil }) else { throw refuse("bad-shape") }
        let x = rec["x"] ?? .null
        try fields(x, ["g", "m", "r"])
        guard maps.allSatisfy({ x[$0.0]?.pairs != nil }) else { throw refuse("bad-shape") }
        var state = OrderState()
        var (usedDevices, usedHosts) = (Set<Int>(), Set<Int>())
        for dead in [false, true] {
            for (map, path) in maps {
                for (key, value) in (dead ? x : rec)[map]?.pairs ?? [] {
                    var full = key
                    if map != "g" {
                        let (host, session) = try rowHost(key, hosts: hosts.count)
                        usedHosts.insert(host)
                        full = hosts[host] + "\n" + session
                    } else if !uuid(key) {
                        throw refuse("bad-key")
                    }
                    guard case let .array(r) = value, r.count == (!dead && map == "r" ? 4 : 3) else {
                        throw refuse("bad-shape")
                    }
                    guard let counter = r[0].whole, let device = r[1].whole else { throw refuse("range") }
                    guard device < devices.count else { throw refuse("index") }
                    usedDevices.insert(Int(device))
                    let pinned = !dead && map == "r" && r[3].number == 1
                    let register = GroupRegister(value: dead ? nil : r[2].text, counter: counter,
                                                 deviceTag: devices[Int(device)], tombstone: dead,
                                                 day: dead ? r[2].whole : nil, pinned: pinned)
                    let valid = dead ? (register.day ?? .max) <= 100_000
                        : map == "r" ? fractional(register.value) && (register.pinned || r[3].number == 0)
                        : map == "m" ? r[2].isNull || uuid(register.value) : name(register.value)
                    guard valid else { throw refuse("range") }
                    state[keyPath: path][full] = register
                }
            }
        }
        for (map, _) in maps where (rec[map]?.pairs ?? []).contains(where: { x[map]?[$0.0] != nil }) {
            throw refuse("both-maps")
        }
        let counts = ["r", "m", "g"].map { rec[$0]?.pairs?.count ?? 0 }
        guard !limits || counts[0] <= 500 && counts[1] <= 500 && counts[2] <= 32 else { throw refuse("limit") }
        guard usedDevices.count == devices.count, usedHosts.count == hosts.count else { throw refuse("unused") }
        return state
    }

    static func fields(_ node: JSONNode, _ names: Set<String>) throws {
        guard let pairs = node.pairs else { throw refuse("bad-shape") }
        if pairs.contains(where: { !names.contains($0.0) }) { throw refuse("unknown-field") }
        if names.contains(where: { name in !pairs.contains { $0.0 == name } }) { throw refuse("missing-field") }
    }

    static func table(_ node: JSONNode?, _ valid: (String) -> Bool) throws -> [String] {
        guard case let .array(items)? = node else { throw refuse("bad-shape") }
        guard items.count <= 64 else { throw refuse("limit") }
        let list = items.compactMap { $0.text.flatMap { valid($0) ? $0 : nil } }
        guard list.count == items.count else { throw refuse("range") }
        for (a, b) in zip(list, list.dropFirst()) where !ordinal(a, b) {
            throw refuse(a.utf16.elementsEqual(b.utf16) ? "duplicate" : "unsorted")
        }
        return list
    }

    static func rowHost(_ key: String, hosts: Int) throws -> (Int, String) {
        let units = Array(key.utf16)
        guard let at = units.firstIndex(of: 10), at > 0 else { throw refuse("bad-key") }
        let index = String(decoding: units[..<at], as: UTF16.self)
        let session = String(decoding: units[(at + 1)...], as: UTF16.self)
        guard index == "0" || index.first != "0" && index.utf8.allSatisfy({ (48 ... 57).contains($0) }),
              (1 ... 128).contains(session.unicodeScalars.count), !badText(session) else { throw refuse("bad-key") }
        guard let host = Int(index), host < hosts else { throw refuse("index") }
        return (host, session)
    }

    private static func isHex(_ byte: UInt8) -> Bool { (48 ... 57).contains(byte) || (97 ... 102).contains(byte) }
    private static func fractional(_ text: String?) -> Bool {
        guard let bytes = text?.utf8, (1 ... 32).contains(bytes.count) else { return false }
        return bytes.allSatisfy { (48 ... 57).contains($0) || (97 ... 122).contains($0) }
    }

    static func uuid(_ text: String?) -> Bool {
        guard let bytes = text.map({ Array($0.utf8) }), bytes.count == 36 else { return false }
        return bytes.indices.allSatisfy { [8, 13, 18, 23].contains($0) ? bytes[$0] == 45 : isHex(bytes[$0]) }
    }

    /// C0 and C1 controls; JSONReader reads a lone surrogate as U+0000, so it is refused here, as text.
    static func badText(_ text: String) -> Bool {
        text.unicodeScalars.contains { $0.value < 32 || (127 ..< 160).contains($0.value) }
    }

    /// A group name: 1-40 code points, no controls, nothing trim would remove (Zs, tab, line terminators).
    /// JavaScript trim's set: Foundation's also holds U+0085 (NEL), which JS keeps, so a NEL is refused, not trimmed.
    static let space = CharacterSet.whitespacesAndNewlines.union(CharacterSet(charactersIn: "\u{FEFF}"))
        .subtracting(CharacterSet(charactersIn: "\u{85}"))
    private static func name(_ text: String?) -> Bool {
        guard let text, (1 ... 40).contains(text.unicodeScalars.count), !badText(text) else { return false }
        return text.unicodeScalars.elementsEqual(text.trimmingCharacters(in: space).unicodeScalars)
    }

    /// The canonical record, as FromMergeForm: undated tombstones as of nowDay; with age, over 30 days dropped.
    static func encode(_ state: OrderState, nowDay: Int64, age: Bool = false) -> String {
        let entries = maps.flatMap { map, path in state[keyPath: path].map { (map, $0.key, $0.value) } }
            .filter { !age || !$0.2.tombstone || nowDay - min($0.2.day ?? nowDay, nowDay) <= 30 }
        let devices = Set(entries.map(\.2.deviceTag)).sorted(by: ordinal)
        let hosts = Set(entries.filter { $0.0 != "g" }.map { host(of: $0.1) }).sorted(by: ordinal)
        let device = Dictionary(uniqueKeysWithValues: devices.enumerated().map { ($1, $0) })
        let hostIndex = Dictionary(uniqueKeysWithValues: hosts.enumerated().map { ($1, $0) })
        var objects: [String: [(String, String)]] = [:]
        for (map, key, r) in entries {
            let host = host(of: key)
            let compact = map == "g" ? key : "\(hostIndex[host] ?? 0)" + key.dropFirst(host.count)
            let last = r.tombstone ? "\(r.day ?? nowDay)"
                : (r.value.map(quote) ?? "null") + (map == "r" ? (r.pinned ? ",1" : ",0") : "")
            let cells = "[\(r.counter),\(device[r.deviceTag] ?? 0),\(last)]"
            objects[(r.tombstone ? "x" : "") + map, default: []].append((compact, cells))
        }
        func object(_ name: String) -> String {
            let sorted = (objects[name] ?? []).sorted { ordinal($0.0, $1.0) }
            return "{" + sorted.map { quote($0.0) + ":" + $0.1 }.joined(separator: ",") + "}"
        }
        func array(_ list: [String]) -> String { "[" + list.map(quote).joined(separator: ",") + "]" }
        return #"{"d":\#(array(devices)),"g":\#(object("g")),"h":\#(array(hosts)),"m":\#(object("m")),"#
            + #""r":\#(object("r")),"v":1,"x":{"g":\#(object("xg")),"m":\#(object("xm")),"r":\#(object("xr"))}}"#
    }

    private static func host(of key: String) -> String { String(key.prefix { $0 != "\n" }) }
    /// JSON.stringify's spelling, as OrderMerge.Quote: short escapes, other controls as \u00xx, the rest as is.
    static func quote(_ text: String) -> String {
        let short: [UInt32: String] = [34: "\\\"", 92: "\\\\", 8: "\\b", 12: "\\f", 10: "\\n", 13: "\\r", 9: "\\t"]
        return "\"" + text.unicodeScalars.map { s in
            short[s.value] ?? (s.value < 32 ? String(format: "\\u%04x", s.value) : String(s))
        }.joined() + "\""
    }

    /// Counter, then device tag as bytes, then a tombstone over a value, then the value's JSON text.
    static func compare(_ a: GroupRegister, _ b: GroupRegister, row: Bool) -> Int {
        if a.counter != b.counter { return a.counter < b.counter ? -1 : 1 }
        if !a.deviceTag.utf16.elementsEqual(b.deviceTag.utf16) { return ordinal(a.deviceTag, b.deviceTag) ? -1 : 1 }
        if a.tombstone != b.tombstone { return a.tombstone ? 1 : -1 }
        func text(_ r: GroupRegister) -> String {
            let value = r.value.map(quote) ?? "null"
            return row && !r.tombstone ? #"{"key":\#(value),"pinned":\#(r.pinned)}"# : value
        }
        let (x, y) = (text(a), text(b))
        return x.utf16.elementsEqual(y.utf16) ? 0 : ordinal(x, y) ? -1 : 1
    }

    /// The winner of two copies, as MergeRegisters: equal tombstones keep the dated one; two days throw.
    static func merge(_ a: GroupRegister?, _ b: GroupRegister?, row: Bool) throws -> GroupRegister? {
        guard let a, let b else { return a ?? b }
        let compared = compare(a, b, row: row)
        if compared == 0, a.tombstone {
            if let x = a.day, let y = b.day, x != y { throw refuse("conflicting-tombstone") }
            return a.day != nil ? a : b
        }
        return compared >= 0 ? a : b
    }

    static func merge(_ a: OrderState, _ b: OrderState) throws -> OrderState {
        var out = a
        for (map, path) in maps {
            for (key, register) in b[keyPath: path] {
                out[keyPath: path][key] = try merge(out[keyPath: path][key], register, row: map == "r")
            }
        }
        return out
    }

    static func nextCounter(_ state: OrderState) -> Int64 {
        (maps.flatMap { state[keyPath: $0.1].values.map(\.counter) }.max() ?? 0) + 1
    }
}

/// JSON as OrderRecord.cs reads it, keeping object members in order.
enum JSONNode {
    case object([(String, JSONNode)]), array([JSONNode]), string(String), number(Double), bool(Bool), null
    var pairs: [(String, JSONNode)]? { if case let .object(pairs) = self { pairs } else { nil } }
    var text: String? { if case let .string(text) = self { text } else { nil } }
    var number: Double? { if case let .number(number) = self { number } else { nil } }
    var isNull: Bool { if case .null = self { true } else { false } }
    subscript(key: String) -> JSONNode? { pairs?.first { $0.0 == key }?.1 }

    var whole: Int64? {
        guard let n = number, n >= 0, n <= 9_007_199_254_740_991, n.rounded() == n else { return nil }
        return Int64(n)
    }
}

/// Reads JSON, noting whether it was canonical (JSON.stringify, sorted keys), and lone surrogates as U+0000.
struct JSONReader {
    let units: [UInt16]
    var at = 0, canonical = true
    private static let bad = OrderRecordError(code: "bad-json")
    private var peek: UInt16? { at < units.count ? units[at] : nil }
    mutating func document() throws -> JSONNode {
        let node = try value(depth: 0)
        skipSpace()
        if at == units.count { return node } else { throw Self.bad }
    }

    private mutating func skipSpace() {
        while let c = peek, [0x20, 0x09, 0x0A, 0x0D].contains(c) { (at, canonical) = (at + 1, false) }
    }

    private mutating func expect(_ c: UInt16) throws { if peek != c { throw Self.bad } else { at += 1 } }
    private mutating func word(_ text: String) throws { for unit in text.utf16 { try expect(unit) } }
    /// Opens a container: true when it is empty and already closed. `more`: true after a comma.
    private mutating func open(_ close: UInt16) -> Bool {
        at += 1
        skipSpace()
        if peek == close { at += 1 }
        return units[at - 1] == close
    }

    private mutating func more(_ close: UInt16) throws -> Bool {
        skipSpace()
        if peek == 0x2C { at += 1; return true }
        try expect(close)
        return false
    }

    /// Deeper than OrderRecord.cs reads is refused there as not canonical, before the rest is read.
    private mutating func value(depth: Int) throws -> JSONNode {
        guard depth <= 256 else { throw OrderRecordError(code: "not-canonical") }
        skipSpace()
        switch peek {
        case 0x7B:
            var (pairs, last) = ([(String, JSONNode)](), [UInt16]?.none)
            if open(0x7D) { return .object(pairs) }
            repeat {
                skipSpace()
                let (key, raw) = try string()
                if let last, !last.lexicographicallyPrecedes(raw) { canonical = false }
                last = raw
                skipSpace()
                try expect(0x3A)
                try pairs.append((key, value(depth: depth + 1)))
            } while try more(0x7D)
            return .object(pairs)
        case 0x5B:
            var items: [JSONNode] = []
            if open(0x5D) { return .array(items) }
            repeat { try items.append(value(depth: depth + 1)) } while try more(0x5D)
            return .array(items)
        case 0x22: return try .string(string().0)
        case 0x74: try word("true"); return .bool(true)
        case 0x66: try word("false"); return .bool(false)
        case 0x6E: try word("null"); return .null
        default: return try .number(number())
        }
    }

    private mutating func digits() -> Int {
        let start = at
        while let c = peek, (0x30 ... 0x39).contains(c) { at += 1 }
        return at - start
    }

    /// Canonical as JSON.stringify writes a number: a plain integer, or a fraction with no exponent.
    private mutating func number() throws -> Double {
        let start = at
        if peek == 0x2D { at += 1 }
        let lead = peek
        let whole = digits()
        guard whole > 0, lead != 0x30 || whole == 1 else { throw Self.bad }
        var plain = true
        for (mark, sign) in [(UInt16(0x2E), false), (0x65, true)] where peek == mark || sign && peek == 0x45 {
            (at, plain) = (at + 1, false)
            if sign, peek == 0x2B || peek == 0x2D { at += 1 }
            guard digits() > 0 else { throw Self.bad }
        }
        let text = String(decoding: units[start ..< at], as: UTF16.self)
        guard let value = Double(text) else { throw Self.bad }
        let exact = plain ? abs(value) < 9e18 && String(Int64(value)) == text
            : value.rounded() != value && !text.contains { $0 == "e" || $0 == "E" } && text == "\(value)"
        if !exact { canonical = false }
        return value
    }

    /// The string, with lone surrogates as U+0000, and its UTF-16 as read, by which keys are ordered.
    private mutating func string() throws -> (String, [UInt16]) {
        try expect(0x22)
        let short: [UInt16: UInt16] = [0x22: 0x22, 0x5C: 0x5C, 0x2F: 0x2F, 0x62: 8, 0x66: 12, 0x6E: 10, 0x72: 13,
                                       0x74: 9]
        var (out, escaped) = ([UInt16](), false)
        while true {
            guard let c = peek, c >= 0x20 else { throw Self.bad }
            at += 1
            if c == 0x22 { break }
            guard c == 0x5C else { out.append(c); continue }
            guard let e = peek else { throw Self.bad }
            at += 1
            if let unit = short[e] {
                out.append(unit)
                if e == 0x2F { canonical = false }
                continue
            }
            let hex = at + 4 <= units.count ? String(decoding: units[at ..< at + 4], as: UTF16.self) : ""
            guard e == 0x75, hex.utf8.count == 4, hex.allSatisfy(\.isHexDigit), let code = UInt16(hex, radix: 16)
            else { throw Self.bad }
            at += 4
            let surrogate = UTF16.isLeadSurrogate(code) || UTF16.isTrailSurrogate(code)
            let needed = surrogate || code < 0x20 && ![8, 9, 10, 12, 13].contains(code)
            if hex != String(format: "%04x", UInt32(code)) || !needed { canonical = false }
            escaped = escaped || surrogate
            out.append(code)
        }
        // A lone surrogate can only be escaped; an escaped pair beside one is refused as text, not spelling.
        var text = String(decoding: out, as: UTF16.self)
        if text.utf16.elementsEqual(out) { canonical = canonical && !escaped } else {
            text = String(decoding: out.map { UTF16.isLeadSurrogate($0) || UTF16.isTrailSurrogate($0) ? 0 : $0 },
                          as: UTF16.self)
        }
        return (text, out)
    }
}
