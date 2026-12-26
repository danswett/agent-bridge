@testable import AgentBridgeAppleCore
import Foundation
import Testing

/// Exercise the checked-in protocol fixtures directly. A missing record or empty
/// case list must fail the test instead of silently running zero assertions.
struct ProtocolVectors {
    private let records: JSONValue

    init(_ suite: String) throws {
        let root = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent().deletingLastPathComponent()
            .deletingLastPathComponent().deletingLastPathComponent()
        let data = try Data(contentsOf: root.appending(path: "docs/protocol/vectors/\(suite).json"))
        let file = try JSONDecoder().decode(JSONValue.self, from: data)
        records = try #require(file["records"])
    }

    func cases(_ record: String, _ verdict: String) throws -> [String: JSONValue] {
        let rows = try #require(records[record]?[verdict]?.array)
        try #require(!rows.isEmpty)
        var results: [String: JSONValue] = [:]
        for row in rows {
            let name = try #require(row["name"]?.string)
            let payload = try #require(row["json"])
            results[name] = payload
        }
        try #require(results.count == rows.count)
        return results
    }
}
