import Foundation

/// The marker record's plaintext (order-records.md §4) as pwa/js/order-record.js reads and writes it;
/// Windows has no marker codec yet. Local markers map a real "host\nsession" key to its last seen turn;
/// the record holds at most 90, keyed by an index into its sorted host table.
enum MarkerRecord {
    static let limit = 90

    struct Fit: Equatable {
        var text: String?
        var fullySynced: Bool
        var omitted: [String]
        var reason: String?
    }

    private static func refuse(_ code: String) -> OrderRecordError { OrderRecord.refuse(code) }
    private static func validHost(_ text: String) -> Bool {
        text.unicodeScalars.count <= 64 && !OrderRecord.badText(text)
    }

    /// parseMarker then decodeMarkers: refuses a record whole with the PWA's code, in its order.
    static func parse(_ text: String) throws -> [String: Int64] {
        guard text.utf8.count <= OrderRecord.maxPlaintextBytes else { throw refuse("too-large") }
        var reader = JSONReader(units: Array(text.utf16))
        let rec = try reader.document()
        guard reader.canonical else { throw refuse("not-canonical") }
        try OrderRecord.fields(rec, ["h", "t", "v"])
        guard rec["v"]?.number == 1 else { throw refuse("bad-version") }
        let hosts = try OrderRecord.table(rec["h"], validHost)
        guard let pairs = rec["t"]?.pairs else { throw refuse("bad-shape") }
        guard pairs.count <= limit else { throw refuse("limit") }
        var (used, markers) = (Set<Int>(), [String: Int64]())
        for (key, value) in pairs {
            let (index, session) = try OrderRecord.rowHost(key, hosts: hosts.count)
            guard let turn = value.whole else { throw refuse("range") }
            used.insert(index)
            markers[hosts[index] + "\n" + session] = turn
        }
        guard used.count == hosts.count else { throw refuse("unused") }
        return markers
    }

    /// markerRecord: the sorted host table, and each entry keyed by its host's index.
    private static func record(_ markers: [String: Int64]) throws -> (hosts: [String], entries: [String: Int64]) {
        var split: [(String, String, Int64)] = []
        for (key, turn) in markers {
            let units = Array(key.utf16)
            guard let at = units.firstIndex(of: 10) else { throw refuse("bad-key") }
            let host = String(decoding: units[..<at], as: UTF16.self)
            let session = String(decoding: units[(at + 1)...], as: UTF16.self)
            _ = try OrderRecord.table(.array([.string(host)]), validHost)
            _ = try OrderRecord.rowHost("0\n" + session, hosts: 1)
            guard (0 ... 9_007_199_254_740_991).contains(turn) else { throw refuse("range") }
            split.append((host, session, turn))
        }
        let hosts = Set(split.map { (entry: (String, String, Int64)) -> String in entry.0 })
            .sorted(by: OrderRecord.ordinal)
        var (index, entries) = ([String: Int](), [String: Int64]())
        for (i, host) in hosts.enumerated() { index[host] = i }
        for (host, session, turn) in split { entries["\(index[host] ?? 0)\n" + session] = turn }
        return (hosts, entries)
    }

    /// encodeMarkers: the canonical record, refused like a read one (over 90 entries is `limit`).
    static func encode(_ markers: [String: Int64]) throws -> String {
        let (hosts, entries) = try record(markers)
        let table = hosts.map(OrderRecord.quote).joined(separator: ",")
        let turns = entries.keys.sorted(by: OrderRecord.ordinal).map { (key: String) -> String in
            OrderRecord.quote(key) + ":" + String(entries[key] ?? 0)
        }
        let text = #"{"h":[\#(table)],"t":{\#(turns.joined(separator: ","))},"v":1}"#
        _ = try parse(text)
        return text
    }

    /// mergeMarkerRecords: the higher turn of each key. The union can exceed 90; fit trims it when writing.
    static func merge(_ a: String, _ b: String) throws -> [String: Int64] {
        try parse(a).merging(parse(b)) { (x: Int64, y: Int64) -> Int64 in max(x, y) }
    }

    /// fitMarkers: over 90, ended rows go first (oldest day first), then rows from the bottom of rowOrder.
    static func fit(_ markers: [String: Int64], ended: [String: Int64] = [:], rowOrder: [String] = []) throws -> Fit {
        _ = try record(markers)
        guard ended.values.allSatisfy({ (day: Int64) -> Bool in (0 ... 100_000).contains(day) }) else {
            throw refuse("range")
        }
        var position: [String: Int] = [:]
        for (index, key) in rowOrder.enumerated() { position[key] = index }
        let keys = markers.keys.sorted { (a: String, b: String) -> Bool in
            let (x, y) = (ended[a], ended[b])
            if (x == nil) != (y == nil) { return x != nil }
            if let x, let y, x != y { return x < y }
            let (p, q) = (position[a] ?? rowOrder.count, position[b] ?? rowOrder.count)
            return p != q ? p > q : OrderRecord.ordinal(a, b)
        }
        let omitted = Array(keys.prefix(max(0, keys.count - limit)))
        let dropped = Set(omitted)
        let keep = markers.filter { (entry: (key: String, value: Int64)) -> Bool in !dropped.contains(entry.key) }
        guard try record(keep).hosts.count <= 64 else {
            return Fit(text: nil, fullySynced: false, omitted: [], reason: "limit")
        }
        return try Fit(text: encode(keep), fullySynced: omitted.isEmpty, omitted: omitted, reason: nil)
    }
}
