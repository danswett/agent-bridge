import Foundation

/// Row registers for Your order (session-order-roaming.md §5), as pwa/js/order-rows.js and OrderRows.cs: a row's
/// fractional key places it among the rows that have one, so a move on one device lands in the same place on another.
enum OrderRows {
    private static let digits = Array("0123456789abcdefghijklmnopqrstuvwxyz".utf16)

    /// A key strictly between lo ("" for none) and hi (nil for none), in code unit order; nil if there is none of at
    /// most 32 digits.
    static func keyBetween(_ lo: String, _ hi: String?) -> String? {
        if let hi, !OrderRecord.ordinal(lo, hi) { return nil }
        let low = Array(lo.utf16)
        var high = hi.map { Array($0.utf16) }
        var out: [UInt16] = []
        for i in 0 ..< 32 {
            let x: Int? = i < low.count ? digits.firstIndex(of: low[i]) : 0
            let y: Int? = if let high { i < high.count ? digits.firstIndex(of: high[i]) : 0 } else { 36 }
            guard let x, let y else { return nil }
            if x == y {
                out.append(digits[x])
                continue
            }
            let mid = (x + y) / 2
            if mid > x { return String(decoding: out + [digits[mid]], as: UTF16.self) }
            out.append(digits[x])
            high = nil
        }
        return nil
    }

    /// n keys evenly spread, in order, each three digits: room for 500 rows and inserts between them.
    static func spread(_ n: Int) -> [String] {
        (0 ..< n).map { (i: Int) -> String in
            let key = String((i + 1) * 46656 / (n + 1), radix: 36)
            return String(repeating: "0", count: max(0, 3 - key.count)) + key
        }
    }

    /// The live row registers by fractional key, then device tag, then row, in code unit order (orderedRows).
    static func orderedRows(_ rows: [String: GroupRegister]) -> [Row] {
        let fields = { (r: Row) -> [String] in [r.register.value ?? "", r.register.deviceTag, r.row] }
        let live: [Row] = rows.filter { !$0.value.tombstone }.map { (row: $0.key, register: $0.value) }
        return live.sorted { (a: Row, b: Row) -> Bool in
            for (x, y) in zip(fields(a), fields(b)) where !x.utf16.elementsEqual(y.utf16) {
                return OrderRecord.ordinal(x, y)
            }
            return false
        }
    }

    typealias Row = (row: String, register: GroupRegister)

    /// The lists a merge state draws, from the lists this device has. Rows with a register take the register's order
    /// and pin among the slots such rows hold; rows without one keep their slots, and a registered row not seen here
    /// goes just before its successor in the register order (or last).
    static func arrangeRows(_ rows: [String: GroupRegister], pinned: [String], order: [String])
        -> (pinned: [String], order: [String])
    {
        let ordered = orderedRows(rows)
        let pinOf = Dictionary(ordered.map { ($0.row, $0.register.pinned) }, uniquingKeysWith: { a, _ in a })
        func fill(_ local: [String], _ want: Bool) -> [String] {
            let target = ordered.filter { $0.register.pinned == want }.map(\.row)
            let here = Set(local)
            var (out, t) = ([String](), 0)
            for key in local {
                guard pinOf[key] != nil else {
                    out.append(key)
                    continue
                }
                while t < target.count, !here.contains(target[t]) {
                    out.append(target[t])
                    t += 1
                }
                if t < target.count {
                    out.append(target[t])
                    t += 1
                }
            }
            return out + target[t...]
        }
        // A row whose register moved it to the other list takes a slot there as an unseen row would.
        let stay = { (list: [String], want: Bool) -> [String] in
            list.filter { (key: String) -> Bool in pinOf[key] == nil || pinOf[key] == want }
        }
        let top = fill(stay(pinned, true), true)
        let pins = Set(top)
        return (top, fill(stay(order, false), false).filter { !pins.contains($0) })
    }

    /// The record to write, as pwa/js/order-writer.js's fitOrder: a projection, never the merge state. Tombstones over
    /// 30 days old are dropped; live rows past 500 by (key, device tag, row) are left out with their memberships, then
    /// ended rows (by the day each ended, oldest first) while the sealed record is too large. Throws the reader's code
    /// when what is left still isn't a record.
    static func fit(_ merge: OrderState, nowDay: Int64, ended: [String: Int64] = [:]) throws
        -> (text: String, omitted: [String])
    {
        guard ([nowDay] + ended.values).allSatisfy({ (0 ... 100_000).contains($0) }) else {
            throw OrderRecord.refuse("range")
        }
        // An undated local tombstone is refused, never stamped (order-records.md §5), as fitOrder's "range".
        let registers = [merge.rows, merge.membership, merge.groups].flatMap(\.values)
        guard !registers.contains(where: { $0.tombstone && $0.day == nil }) else { throw OrderRecord.refuse("range") }
        var state = merge
        var omitted: [String] = []
        func leaveOut(_ key: String) {
            state.rows[key] = nil
            state.membership[key] = nil
            omitted.append(key)
        }
        let rows = orderedRows(state.rows).map(\.row)
        rows.dropFirst(500).forEach(leaveOut)
        var candidates = rows.prefix(500).filter { ended[$0] != nil }.sorted { (a: String, b: String) -> Bool in
            let (x, y) = (ended[a] ?? 0, ended[b] ?? 0)
            return x != y ? x < y : OrderRecord.ordinal(a, b)
        }
        var text = OrderRecord.encode(state, nowDay: nowDay, age: true)
        while text.utf8.count > OrderRecord.maxPlaintextBytes, !candidates.isEmpty {
            leaveOut(candidates.removeFirst())
            text = OrderRecord.encode(state, nowDay: nowDay, age: true)
        }
        _ = try OrderRecord.parse(text)
        return (text, omitted)
    }
}
