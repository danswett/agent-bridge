import AgentBridgeAppleCore
@testable import AgentBridgeClientState
import Foundation
import Testing

private func readSession(_ turn: String?, updated: String = "v1") throws -> BridgeSession {
    var activity: [String: JSONValue] = ["currentTool": .object(["name": .string("read")])]
    activity["responseTurn"] = turn.map(JSONValue.string)
    if turn != nil {
        activity["response"] = .string("Example")
    }
    return try #require(BridgeSession(json: .object([
        "id": .string("row"), "activity": .object(activity), "updatedAt": .string(updated),
    ])))
}

@MainActor @Test func migrationBaselinesExistingRowsAndOnlyNewTurnsAreUnread() throws {
    let suite = "ReadMarkers.\(UUID().uuidString)"
    let defaults = try #require(UserDefaults(suiteName: suite))
    defer { defaults.removePersistentDomain(forName: suite) }
    let id = "first:row"
    defaults.set([id], forKey: "bridge.local.local.order")
    defaults.set([id: "old timestamp"], forKey: "bridge.local.local.read")
    let store = BridgeStore(listDefaults: defaults)
    store.setListMode(.live)
    let host = HostStore(id: "first", name: "Example", isLocal: false) { throw RelayError.disconnected }
    let first = try readSession("a")
    let later = try readSession("b")
    store.registerSessions([first], host: host)
    #expect(!store.isUnread(SessionEntry(session: first, host: host)))
    let toolUpdate = try readSession("a", updated: "v2")
    store.registerSessions([toolUpdate], host: host)
    #expect(!store.isUnread(SessionEntry(session: toolUpdate, host: host)))
    let entry = SessionEntry(session: later, host: host)
    store.registerSessions([later], host: host)
    #expect(store.isUnread(entry))
    #expect(!store.isUnread(SessionEntry(session: later, host: host, ended: true)))
    store.selectedSessionID = entry.id
    let original = try #require(store.readTarget(for: entry))
    store.setListMode(.live)
    #expect(store.readTarget(for: entry) != original)
    #expect(store.isUnread(entry))
    store.markRead(entry)
    store.setListMode(.live)
    #expect(!store.isUnread(entry))
    #expect(defaults.dictionary(forKey: "bridge.local.local.read.turns.v1") as? [String: String] == [id: "b"])
}

@Test func firstReplyAfterAnEmptyRowIsUnreadButUnknownTurnsStayQuiet() throws {
    let id = "machine:row"
    var first = SessionReadState()
    let empty = try readSession(nil)
    let reply = try readSession("new")
    first.register([empty], machine: "machine", keeping: [id])
    first.register([reply], machine: "machine", keeping: [id])
    #expect(first.isUnread(reply, id: id))
    #expect(!first.isUnread(empty, id: id))
    var other = SessionReadState()
    other.register([reply], machine: "machine", keeping: [id])
    #expect(!other.isUnread(reply, id: id))
}

@Test func interruptedVisibilityRequiresAFreshFullSecond() async {
    let interrupted = Task {
        await VisibleReply.waitUntilRead { delay in
            #expect(delay == .seconds(1))
            withUnsafeCurrentTask { $0?.cancel() }
        }
    }
    #expect(await !interrupted.value)
    let ready = await VisibleReply.waitUntilRead { delay in
        #expect(delay == .seconds(1))
    }
    #expect(ready)
}
