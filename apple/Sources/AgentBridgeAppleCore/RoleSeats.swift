import Foundation

/// Which live session holds which role, from the relay's person seat-read (role-ids.md, #4977 R9;
/// pwa/js/role-seats.js and src/AgentBridge.App.Core/RoleSeats.cs, rule for rule). A successor that
/// takes a role's seat takes its predecessor's place in the list: its row key is the role's, not the
/// session's (SessionOrder). Phase 1 trusts the relay's seat store, where only the machine hosting a
/// session can claim a seat for it, fenced by epoch; Phase 2 adds the person's signed succession.
public enum RoleSeats {
    /// What a relay's ready lists when it keeps role seats and answers seat-read.
    public static let capability = "roleSeatsV1"

    /// The row key of a role: a reserved host, a line feed and the role id. The order record's row
    /// key is a host and a session (order-records.md §3), so a role's row roams with no change to it.
    public static let roleHost = "role"

    public static func roleKey(_ roleID: String) -> String {
        SessionOrder.key(machine: roleHost, session: roleID)
    }

    /// Whether a relay's ready frame offers the seat read; a relay that doesn't is never asked.
    public static func offered(ready: JSONValue) -> Bool {
        ready["capabilities"]?.array?.contains(.string(capability)) == true
    }

    /// The person seat-read of every seat of the account (roster-seats-phase1.md "Wire"): no filter.
    public static func readMessage(id: Int) -> JSONValue {
        .object(["t": .string("seat-read"), "id": .number(Double(id))])
    }

    /// The holders a seat-result names, or nil when the relay refused the read, which leaves the
    /// holders as they were. A reply with no seats holds none.
    public static func holders(result: JSONValue) -> [String: String]? {
        guard result["t"]?.string == "seat-result", result["error"]?.string == nil else { return nil }
        return holders(seats: result["seats"])
    }

    /// seats: the seat-result's seats. Session id (lower case) to role id, for the seats held now. A
    /// seat that is malformed, or a session said to hold two roles, counts for nothing: it keeps its own row.
    public static func holders(seats: JSONValue?) -> [String: String] {
        var held: [String: String] = [:]
        var twice = Set<String>()
        for seat in seats?.array ?? [] {
            guard let role = seat["roleId"]?.string, isUUID(role), let binding = seat["binding"],
                  binding["state"]?.string == "active", let holder = binding["holderSessionId"]?.string?.lowercased(),
                  isUUID(holder) else { continue }
            if let was = held[holder], was != role {
                twice.insert(holder)
            }
            held[holder] = role
        }
        for id in twice {
            held[id] = nil
        }
        return held
    }

    /// Lower-case hex, 8-4-4-4-12, as the PWA's pattern.
    static func isUUID(_ text: String) -> Bool {
        let bytes = Array(text.utf8)
        guard bytes.count == 36 else { return false }
        return bytes.indices.allSatisfy { (index: Int) -> Bool in
            let byte = bytes[index]
            if [8, 13, 18, 23].contains(index) {
                return byte == UInt8(ascii: "-")
            }
            return (UInt8(ascii: "0") ... UInt8(ascii: "9")).contains(byte)
                || (UInt8(ascii: "a") ... UInt8(ascii: "f")).contains(byte)
        }
    }
}
