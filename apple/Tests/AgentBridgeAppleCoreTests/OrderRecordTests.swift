@testable import AgentBridgeAppleCore
import Foundation
import Testing

/// docs/protocol/vectors/order-records.json's order section, and OrderRecordTests.cs and OrderMergeTests.cs in part.
private let tag0 = String(repeating: "0", count: 32), work = "11111111-1111-4111-8111-111111111111"

private func vectors(_ kind: String) throws -> [[String: Any]] {
    var url = URL(fileURLWithPath: #filePath)
    for _ in 0 ..< 4 { url.deleteLastPathComponent() }
    let data = try Data(contentsOf: url.appendingPathComponent("docs/protocol/vectors/order-records.json"))
    let root = try JSONSerialization.jsonObject(with: data) as? [String: Any]
    return try #require((root?["order"] as? [String: Any])?[kind] as? [[String: Any]])
}

private func code(_ text: String) -> String? {
    do { _ = try OrderRecord.parse(text); return nil } catch { return (error as? OrderRecordError)?.code ?? "?" }
}

private func reg(_ n: Int64, _ tag: String = tag0, _ value: String? = "a", day: Int64? = nil, pin: Bool = false)
    -> GroupRegister
{
    GroupRegister(value: value, counter: n, deviceTag: tag, tombstone: day != nil, day: day, pinned: pin)
}

/// A vector's mergeForm (OrderRecord.ToMergeForm), and a limits vector's record as OrderRecordTests.Build makes it.
private func state(_ form: [String: Any]) -> OrderState {
    let map = { (name: String) -> [String: GroupRegister] in
        (form[name] as? [String: [String: Any]] ?? [:]).mapValues { (r: [String: Any]) -> GroupRegister in
            let row = r["value"] as? [String: Any]
            let int = { (key: String) -> Int64? in (r[key] as? NSNumber)?.int64Value }
            return GroupRegister(value: row?["key"] as? String ?? r["value"] as? String, counter: int("counter") ?? -1,
                                 deviceTag: r["deviceTag"] as? String ?? "", tombstone: r["tombstone"] != nil,
                                 day: int("day"), pinned: row?["pinned"] as? Bool ?? false)
        }
    }
    return OrderState(rows: map("rows"), membership: map("membership"), groups: map("groups"))
}

private func build(_ v: [String: Any]) -> String {
    let (count, tag) = ({ (key: String) in v[key] as? Int ?? 0 }, String(repeating: "0", count: 31) + "1")
    func id(_ n: Int, _ series: Int = 8) -> String { "00000000-0000-4000-\(series)000-" + String(format: "%012d", n) }
    var s = OrderState()
    for i in 0 ..< count("groups") { s.groups[id(i)] = reg(Int64(900 + i), tag, "Group \(i)") }
    for i in 0 ..< count("rows") {
        let key = "00" + String(i, radix: 36)
        s.rows["h\(i % 3)\n\(id(i))"] = reg(Int64(i + 1), tag, "k" + key.suffix(3), pin: i % 20 == 0)
    }
    for i in 0 ..< count("memberships") {
        s.membership["h\(4 * i % 3)\n\(id(4 * i))"] = reg(Int64(300 + i), tag, id(i % count("groups")))
    }
    for i in 0 ..< count("tombstones") { s.rows["h0\n\(id(i, 9))"] = reg(Int64(2000 + i), tag, day: 20400) }
    return OrderRecord.encode(s, nowDay: 0)
}

@Test func orderVectorsAreReadRefusedAndWrittenBackByteForByte() throws {
    for kind in ["valid", "refused", "merge", "limits"] {
        for v in try vectors(kind) {
            let text = kind == "limits" ? build(v) : v["text"] as? String ?? ""
            #expect(code(text) == v["code"] as? String, "\(v["name"] ?? "")")
            guard v["code"] == nil, let parsed = try? OrderRecord.parse(text) else { continue }
            #expect(Array(OrderRecord.encode(parsed, nowDay: 0).utf8) == Array(text.utf8), "\(v["name"] ?? "")")
            #expect(try OrderRecord.merge(parsed, parsed) == parsed)
            if let form = v["mergeForm"] as? [String: Any] { #expect(state(form) == parsed) }
            #expect(kind != "limits" || text.utf8.count == 43616)
        }
    }
}

@Test func spellingHostIndicesSizeAndNamesAreRefusedAsOnWindows() {
    for text in [#"{"a":1,"a":1}"#, "1e400", #"{"a":"\u0061"}"#, String(repeating: "[", count: 30000)] {
        #expect(code(text) == "not-canonical")
    }
    #expect(code(String(repeating: " ", count: OrderRecord.maxPlaintextBytes + 1)) == "too-large")
    for host in ["-5", "01", "a1", "0x"] {
        let rows = #"{"d":["\#(tag0)"],"g":{},"h":["h"],"m":{},"r":{"\#(host)\ns":[1,0,"a",0]},"v":1,"#
        #expect(code(rows + #""x":{"g":{},"m":{},"r":{}}}"#) == "bad-key")
    }
    let big = OrderState(rows: ["😀\ns": reg(9_007_199_254_740_991, pin: true)])
    #expect(code(OrderRecord.encode(big, nowDay: 0)) == nil)
    for (count, expected) in [(40, nil), (41, "range")] as [(Int, String?)] {
        let groups = [work: reg(1, tag0, String(repeating: "😀", count: count))]
        #expect(code(OrderRecord.encode(OrderState(groups: groups), nowDay: 0)) == expected)
    }
}

@Test func agingDropsTombstonesOver30DaysAndRegistersMergeCommutatively() throws {
    var aged = OrderState()
    for day: Int64 in [69, 70, 101] { aged.rows["h\(day)\ns"] = reg(day, String(format: "%032x", day), day: day) }
    let kept = try OrderRecord.parse(OrderRecord.encode(aged, nowDay: 100, age: true)).rows.keys
    #expect(kept.sorted() == ["h101\ns", "h70\ns"])
    let f = "f" + tag0.dropFirst()
    for (win, lose) in [(reg(2, tag0, "b"), reg(1, f)), (reg(1, f), reg(1, tag0, "z")), (reg(1, day: 3), reg(1)),
                        (reg(1, pin: true), reg(1))]
    {
        #expect(try OrderRecord.merge(win, lose, row: true) == win && OrderRecord.merge(lose, win, row: true) == win)
    }
    #expect(throws: OrderRecordError(code: "conflicting-tombstone")) {
        try OrderRecord.merge(reg(4, day: 7), reg(4, day: 8), row: false)
    }
}

@Test func sessionOrderMergesARecordKeepsItsRowsAndNeverWritesCollapse() throws {
    let text = try #require(try vectors("merge").first?["text"] as? String)
    let storage = try UserDefaultsSessionOrderStorage(#require(UserDefaults(suiteName: UUID().uuidString)))
    let day = { Date(timeIntervalSince1970: 20400 * 86400) }
    let order = SessionOrder(storage: storage, now: day)
    try order.applyOrderRecord(text)
    try order.setGroupCollapsed(work, true)
    #expect(try order.orderRecordText() == text && SessionOrder(storage: storage, now: day).orderRecordText() == text)
    #expect(order.groupOf(String(repeating: "a", count: 32) + "\ns1") == work)
    try order.renameGroup(work, to: "Home")
    #expect(try OrderRecord.parse(order.orderRecordText()).groups[work]?.counter == 9)
}
