@testable import AgentBridgeAppleCore
import Foundation
import Testing

// Case for case with pwa/test/unit/order-roam.test.mjs, and order-record.test.mjs's writer vectors (fitOrder).

@Test func keyBetweenIsStrictlyBetweenItsBoundsAtMost32DigitsOrNil() throws {
    let cases: [(String, String?)] = [("", nil), ("", "a"), ("a", "b"), ("a", "a1"), ("az", "b"), ("zz", nil),
                                      ("a0", "a01"), ("", "001")]
    for (lo, hi) in cases {
        let k = try #require(OrderRows.keyBetween(lo, hi), "\(lo)..\(hi ?? "nil")")
        #expect(OrderRecord.ordinal(lo, k) && hi.map { OrderRecord.ordinal(k, $0) } ?? true)
        #expect((1 ... 32).contains(k.count))
        #expect(k.allSatisfy { (c: Character) -> Bool in c.isASCII && (c.isNumber || c.isLowercase) })
    }
    #expect(OrderRows.keyBetween("a", "a") == nil)
    #expect(OrderRows.keyBetween("b", "a") == nil)
    #expect(OrderRows.keyBetween("a", "a0") == nil, "nothing sorts between a key and itself plus 0")
    #expect(OrderRows.keyBetween(String(repeating: "z", count: 32), nil) == nil)
    var lo = ""
    for _ in 0 ..< 40 {
        guard let k = OrderRows.keyBetween(lo, "b") else { break }
        #expect(OrderRecord.ordinal(lo, k))
        lo = k
    }
    let s = OrderRows.spread(500)
    #expect(zip(s, s.dropFirst()).allSatisfy { OrderRecord.ordinal($0, $1) } && s.allSatisfy { $0.count == 3 })
}

@Test func arrangeRowsReordersRegisteredRowsInTheirSlotsAndLeavesTheOthersPut() {
    let reg = { (k: String) in GroupRegister(value: k, counter: 1, deviceTag: String(repeating: "a", count: 32)) }
    var rows = ["c": reg("1"), "a": reg("2"), "n": reg("3")]
    var out = OrderRows.arrangeRows(rows, pinned: [], order: ["a", "x", "c", "y"])
    #expect(out.pinned == [] && out.order == ["c", "x", "a", "y", "n"])
    rows["x"] = GroupRegister(value: "5", counter: 2, deviceTag: String(repeating: "b", count: 32), pinned: true)
    out = OrderRows.arrangeRows(rows, pinned: ["p"], order: ["a", "x", "c", "y"])
    #expect(out.pinned == ["p", "x"] && out.order == ["c", "a", "y", "n"])
}

private let list = [("a", 3), ("b", 2), ("c", 1)].map { (pair: (String, Int)) -> SessionOrderEntry in
    let (id, n) = pair
    let fields: [String: JSONValue] = ["id": .string(id), "title": .string(id),
                                       "updatedAt": .string(String(format: "2026-11-01T12:00:%02d.000Z", n))]
    return SessionOrderEntry(machine: "h1", session: BridgeSession(json: .object(fields))!)
}

private func key(_ id: String) -> String { SessionOrder.key(machine: "h1", session: id) }

private func device() -> SessionOrder {
    let order = SessionOrder(now: { ISO8601DateFormatter().date(from: "2026-12-16T00:00:00Z") ?? Date() })
    _ = order.arrange(list)
    return order
}

private func view(_ order: SessionOrder) -> [[String]] {
    let r = order.arrange(list)
    return [r.pinned.map(\.session.id), r.sessions.map(\.session.id)]
}

@Test func aMoveAndAPinOnOneDeviceDrawOnAnother() throws {
    let (one, two) = (device(), device())
    #expect(one.place(key("c"), near: key("a")))
    one.setPinned(key("b"), true)
    try two.applyOrderRecord(one.orderRecordText())
    #expect(view(two) == [["b"], ["c", "a"]] && view(two) == view(one))
    #expect(two.isPinned(key("b")))
}

@Test func aListWithNoRoomLeftBetweenTwoKeysIsReKeyedInItsDrawnOrder() throws {
    let order = device()
    for i in 0 ..< 70 { order.place(key(i % 2 == 1 ? "b" : "c"), near: key("a"), after: true) }
    let text = try order.orderRecordText()
    #expect(try OrderRecord.parse(text).rows.values.allSatisfy { ($0.value ?? "").count <= 32 })
    let copy = SessionOrder()
    _ = copy.arrange(list)
    try copy.applyOrderRecord(text)
    #expect(view(copy) == view(order))
}

private let tag0 = String(repeating: "0", count: 32)

/// writerInput in order-record.test.mjs: the merge state a writer.fit vector describes.
private func writerInput(_ c: [String: Any]) -> (state: OrderState, key: (Int) -> String, ended: [String: Int64]) {
    let int = { (name: String) -> Int in (c[name] as? NSNumber)?.intValue ?? 0 }
    let long = c["long"] as? Bool ?? false
    let key = { (i: Int) -> String in
        "h\ns" + String(format: "%04d", i) + (long ? String(repeating: "\u{10000}", count: 123) : "")
    }
    let sid = { (i: Int, s: Int) -> String in "00000000-0000-4000-\(s)000-" + String(format: "%012d", i) }
    var state = OrderState()
    let live = { (value: String?) in GroupRegister(value: value, counter: 1, deviceTag: tag0) }
    for i in 0 ..< int("rows") { state.rows[key(i)] = live(String(format: "%04d", i)) }
    for i in 0 ..< int("memberships") { state.membership[key(i)] = live(nil) }
    let name = String(repeating: "\u{10000}", count: (c["nameCharacters"] as? NSNumber)?.intValue ?? 1)
    for i in 0 ..< int("groups") { state.groups[sid(i, 8)] = live(name) }
    for (i, day) in (c["days"] as? [NSNumber] ?? []).map(\.int64Value).enumerated() {
        let old = GroupRegister(value: nil, counter: 2, deviceTag: String(repeating: "1", count: 32), tombstone: true,
                                day: day)
        state.rows["old\nt\(i)"] = old
        state.membership["old\nt\(i)"] = old
        state.groups[sid(i, 9)] = old
    }
    let ended = (c["ended"] as? [NSNumber] ?? []).map(\.intValue)
    return (state, key, Dictionary(uniqueKeysWithValues: ended.indices.map { (key(ended[$0]), Int64($0)) }))
}

@Test func writerVectorsLeaveOutOnlyExpiredTombstonesExcessRowsAndOldestEndedRows() throws {
    var url = URL(fileURLWithPath: #filePath)
    for _ in 0 ..< 4 { url.deleteLastPathComponent() }
    let data = try Data(contentsOf: url.appendingPathComponent("docs/protocol/vectors/order-records.json"))
    let root = try JSONSerialization.jsonObject(with: data) as? [String: Any]
    let cases = try #require((root?["writer"] as? [String: Any])?["fit"] as? [[String: Any]])
    for c in cases {
        let name = c["name"] as? String ?? ""
        let (state, key, ended) = writerInput(c)
        guard let kept = (c["kept"] as? NSNumber)?.intValue else {
            #expect(throws: OrderRecordError(code: c["reason"] as? String ?? "")) {
                try OrderRows.fit(state, nowDay: 100, ended: ended)
            }
            continue
        }
        let result = try OrderRows.fit(state, nowDay: 100, ended: ended)
        let output = try OrderRecord.parse(result.text)
        #expect(output.rows.values.filter { !$0.tombstone }.count == kept, "\(name)")
        let ends = (c["ended"] as? [NSNumber] ?? []).map(\.intValue)
        let listed = (c["omitted"] as? [NSNumber])?.map(\.intValue)
        let omitted = (listed ?? Array(ends.prefix(int(c["rows"]) - kept))).map(key)
        #expect(result.omitted == omitted, "\(name)")
        var snapshot = state
        let fresh = { (r: GroupRegister) -> Bool in !r.tombstone || 100 - (r.day ?? 0) <= 30 }
        snapshot.rows = snapshot.rows.filter { !omitted.contains($0.key) && fresh($0.value) }
        snapshot.membership = snapshot.membership.filter { !omitted.contains($0.key) && fresh($0.value) }
        snapshot.groups = snapshot.groups.filter { fresh($0.value) }
        #expect(output == snapshot, "\(name): exact projection")
        #expect(result.text.utf8.count <= OrderRecord.maxPlaintextBytes, "\(name)")
        if !ends.isEmpty, let last = omitted.last {
            snapshot.rows[last] = state.rows[last]
            snapshot.membership[last] = state.membership[last]
            #expect(OrderRecord.encode(snapshot, nowDay: 100).utf8.count > OrderRecord.maxPlaintextBytes, "\(name)")
        }
    }
}

private func int(_ value: Any?) -> Int { (value as? NSNumber)?.intValue ?? 0 }

@Test func the500RowBoundaryUsesFractionalKeyThenDeviceTagThenRealRowKey() throws {
    let input = writerInput(["rows": 502]), key = input.key
    var state = input.state
    for k in state.rows.keys { state.rows[k]?.value = "a" }
    state.rows[key(0)]?.deviceTag = String(repeating: "f", count: 32)
    let forward = try OrderRows.fit(state, nowDay: 100)
    #expect(forward.omitted == [key(501), key(0)])
    let reversed = OrderState(rows: Dictionary(uniqueKeysWithValues: state.rows.reversed().map { ($0.key, $0.value) }))
    let reverse = try OrderRows.fit(reversed, nowDay: 100)
    #expect(reverse.text == forward.text && reverse.omitted == forward.omitted)
}

@Test func theWriterRefusesAnUndatedLocalTombstoneRatherThanStampingIt() {
    let undated = GroupRegister(value: nil, counter: 2, deviceTag: tag0, tombstone: true)
    let cases: [(WritableKeyPath<OrderState, [String: GroupRegister]>, String)] = [
        (\.rows, "old\nt0"), (\.membership, "old\nt0"), (\.groups, "00000000-0000-4000-9000-000000000001"),
    ]
    for (path, k) in cases {
        var state = writerInput(["rows": 1]).state
        state[keyPath: path][k] = undated
        let input = state
        for nowDay in [Int64(100), 101] {
            #expect(throws: OrderRecordError(code: "range")) { try OrderRows.fit(input, nowDay: nowDay) }
        }
    }
}

@Test func aUnionPastWhatTheRowStoreCanReadIsRefusedAndThePreviousRowsKept() throws {
    let order = device()
    let reg = GroupRegister(value: "m", counter: 1, deviceTag: tag0)
    let wide = OrderState(rows: Dictionary(uniqueKeysWithValues: (0 ..< 64).map { ("m\($0)\ns", reg) }))
    try order.applyOrderRecord(OrderRecord.encode(wide, nowDay: 100))
    #expect(throws: OrderRecordError(code: "limit")) {
        try order.applyOrderRecord(OrderRecord.encode(OrderState(rows: ["m64\ns": reg]), nowDay: 100))
    }
    #expect(try OrderRecord.parse(order.orderRecordText()).rows.count == 64)
}

@Test func deletingAGroupProjectsItsLiftSoItsOwnRecordKeepsIt() throws {
    let order = device()
    let group = try order.createGroup("G")
    try order.setGroup(key("a"), group)
    try order.setGroup(key("c"), group)
    order.setPinned(key("b"), true)
    order.setPinned(key("b"), false)
    try order.deleteGroup(group)
    #expect(view(order) == [[], ["c", "a", "b"]])
    try order.applyOrderRecord(order.orderRecordText())
    #expect(view(order) == [[], ["c", "a", "b"]])
}
