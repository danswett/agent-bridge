@testable import AgentBridgeAppleCore
import CryptoKit
import Foundation
import Testing

/// docs/protocol/vectors/order-records.json's marker section, as pwa/js/marker-record.test.mjs replays it.
private func markerVectors() throws -> [String: Any] {
    var url = URL(fileURLWithPath: #filePath)
    for _ in 0 ..< 4 { url.deleteLastPathComponent() }
    let data = try Data(contentsOf: url.appendingPathComponent("docs/protocol/vectors/order-records.json"))
    let root = try JSONSerialization.jsonObject(with: data) as? [String: Any]
    return try #require(root?["marker"] as? [String: Any])
}

private func cases(_ name: String) throws -> [[String: Any]] {
    let all = try markerVectors()
    return try #require(all[name] as? [[String: Any]])
}

private func turns(_ object: Any?) -> [MarkerRecord.Key: Int64] {
    var keyed: [MarkerRecord.Key: Int64] = [:]
    for (key, value) in object as? [String: Any] ?? [:] {
        if let turn = (value as? NSNumber)?.int64Value { keyed[MarkerRecord.Key(key)] = turn }
    }
    return keyed
}

private func code(_ body: () throws -> some Any) -> String? {
    do { _ = try body(); return nil } catch { return (error as? OrderRecordError)?.code ?? "?" }
}

private func numbered(_ count: Int, host: (Int) -> String = { (_: Int) -> String in "h" }) -> [MarkerRecord.Key: Int64] {
    var markers: [MarkerRecord.Key: Int64] = [:]
    for i in 0 ..< count { markers[MarkerRecord.Key(host(i) + "\ns\(i)")] = Int64(i) }
    return markers
}

@Test func markerRecordReplaysValidVectors() throws {
    for v in try cases("valid") {
        let text = try #require(v["text"] as? String)
        #expect(try MarkerRecord.parse(text) == turns(v["markers"]))
        #expect(try MarkerRecord.encode(turns(v["markers"])) == text)
    }
}

@Test func markerRecordRefusesVectorsWithTheirCodes() throws {
    for v in try cases("refused") {
        let (name, text) = (v["name"] as? String ?? "", v["text"] as? String ?? "")
        let got = code { try MarkerRecord.parse(text) }
        #expect(got == v["code"] as? String, "\(name)")
    }
    #expect(code { try MarkerRecord.parse(String(repeating: "[", count: 30000)) } == "not-canonical")
    #expect(code { try MarkerRecord.parse(String(repeating: " ", count: 65536)) } == "too-large")
}

@Test func markerRecordMergeKeepsTheHigherTurnAndMayExceedTheLimit() throws {
    let v = try #require(cases("merge").first)
    let (a, b) = try (MarkerRecord.encode(turns(v["a"])), MarkerRecord.encode(turns(v["b"])))
    let result = turns(v["result"])
    #expect(try MarkerRecord.merge(a, b) == result)
    #expect(try MarkerRecord.merge(b, a) == result)
    let merged = try MarkerRecord.encode(result)
    #expect(try MarkerRecord.merge(merged, merged) == result)
    let full = try MarkerRecord.encode(numbered(90))
    #expect(try MarkerRecord.merge(full, MarkerRecord.encode(["h\nextra": 1])).count == 91)
    #expect(code { try MarkerRecord.encode(numbered(91)) } == "limit")
}

@Test func markerRecordKeepsCanonicallyEquivalentHostsApart() throws {
    let (decomposed, composed) = ("e\u{301}", "\u{E9}")
    #expect(decomposed == composed)
    let text = #"{"h":["\#(decomposed)","\#(composed)"],"t":{"0\ns":9,"1\ns":1},"v":1}"#
    let (low, high) = (MarkerRecord.Key(decomposed + "\ns"), MarkerRecord.Key(composed + "\ns"))
    #expect(low != high)
    let markers = try MarkerRecord.parse(text)
    #expect(markers == [low: 9, high: 1])
    #expect(try MarkerRecord.encode(markers) == text)
    let merged = try MarkerRecord.merge(text, MarkerRecord.encode([high: 5]))
    #expect(merged == [low: 9, high: 5])
}

@Test func markerRecordFitDropsEndedThenBottomRows() throws {
    for v in try cases("fit") {
        let count = (v["count"] as? NSNumber)?.intValue ?? 0
        let order = (0 ..< count).map { (i: Int) -> MarkerRecord.Key in MarkerRecord.Key("h\ns\(i)") }
        let fit = try MarkerRecord.fit(numbered(count), ended: turns(v["ended"]), rowOrder: order)
        let omitted = (v["omitted"] as? [String] ?? []).map { (key: String) -> MarkerRecord.Key in
            MarkerRecord.Key(key)
        }
        #expect(fit.omitted == omitted)
        #expect(fit.fullySynced == omitted.isEmpty)
        let text = try #require(fit.text)
        #expect(try MarkerRecord.parse(text).count == 90)
    }
    let hosts = try MarkerRecord.fit(numbered(65) { (i: Int) -> String in "h\(i)" })
    #expect(hosts == MarkerRecord.Fit(text: nil, fullySynced: false, omitted: [], reason: "limit"))
    #expect(code { try MarkerRecord.encode(["h\ns": -1]) } == "range")
    #expect(code { try MarkerRecord.fit(["h\ns": 1], ended: ["h\ns": -1]) } == "range")
}

@Test func markerRecordWorstCaseFitsOneSealedObject() throws {
    let all = try markerVectors()
    let s = try #require(all["sizing"] as? [String: Any])
    let n = { (key: String) -> Int in (s[key] as? NSNumber)?.intValue ?? -1 }
    let run = { (value: Int, count: Int) -> String in
        String(repeating: String(Character(Unicode.Scalar(UInt32(value))!)), count: count)
    }
    let hosts = (0 ..< n("hosts")).map { (i: Int) -> String in run(0x10000 + i, n("hostCharacters")) }
    func worst(_ entries: Int) -> String {
        let keys = (0 ..< entries).map { (i: Int) -> String in
            "\((i + 10) % 64)\n" + run(0x10100 + i, n("sessionCharacters"))
        }
        let turns = keys.sorted(by: OrderRecord.ordinal).map { (key: String) -> String in
            OrderRecord.quote(key) + ":\(n("turn"))"
        }
        let table = hosts.sorted(by: OrderRecord.ordinal).map(OrderRecord.quote).joined(separator: ",")
        return #"{"h":[\#(table)],"t":{\#(turns.joined(separator: ","))},"v":1}"#
    }
    let text = worst(n("entries"))
    #expect(try MarkerRecord.parse(text).count == 90)
    let fields = RecordSeal.Fields(epochID: Data(count: 16), writer: Data(count: 16), counter: 0,
                                   predecessor: Data(count: 32))
    let seal = { (text: String) throws -> Data in
        try RecordSeal.seal(key: SymmetricKey(data: Data(count: 32)),
                            context: RecordSeal.Context(account: "1", kind: "marker", id: "all"),
                            fields: fields, plaintext: Data(text.utf8))
    }
    #expect(try seal(text).count == n("sealedBytes"))
    let next = worst(n("nextRoundEntries"))
    #expect(next.utf8.count + RecordSeal.overhead == n("nextRoundSealedBytes"))
    #expect(throws: RecordSeal.Failure.tooLarge) { _ = try seal(next) }
}
