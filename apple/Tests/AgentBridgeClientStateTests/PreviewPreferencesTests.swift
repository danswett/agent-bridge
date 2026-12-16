import AgentBridgeAppleCore
@testable import AgentBridgeClientState
import Foundation
import Testing

@MainActor @Test func previewListChangesNeverReplaceLivePreferences() throws {
    let suite = "PreviewPreferences.\(UUID().uuidString)"
    let defaults = try #require(UserDefaults(suiteName: suite))
    defer { defaults.removePersistentDomain(forName: suite) }
    let prefix = "bridge.local.local"
    let order = ["first:b", "first:a"]
    defaults.set(order, forKey: prefix + ".order")
    defaults.set(["first:b"], forKey: prefix + ".pins")
    defaults.set(["first:a": "version"], forKey: prefix + ".read")
    defaults.set("recent", forKey: "bridgeSort")
    let store = BridgeStore(listDefaults: defaults)
    let entry = try SessionEntry(session: #require(SampleSessions.sessions.first), host: nil)
    for mode in [BridgeStore.ListMode.samples, .fixture] {
        store.setListMode(mode)
        #expect(store.pinned.isEmpty && store.manualOrder.isEmpty && store.readVersions.isEmpty)
        if store.isSample {
            store.move(entry.id, by: 1)
            #expect(store.manualOrder.contains(entry.id))
        }
        store.togglePin(entry.id)
        store.markRead(entry)
        store.sortOrder = "machine"
        #expect(store.pinned.contains(entry.id))
        #expect(store.sortOrder == "machine")
        #expect(defaults.stringArray(forKey: prefix + ".order") == order)
        #expect(defaults.stringArray(forKey: prefix + ".pins") == ["first:b"])
        #expect(defaults.dictionary(forKey: prefix + ".read") as? [String: String] == ["first:a": "version"])
        #expect(defaults.string(forKey: "bridgeSort") == "recent")
        store.setListMode(.live)
        #expect(store.sortOrder == "recent")
        #expect(store.manualOrder == order)
        #expect(store.pinned == ["first:b"])
        #expect(store.readVersions == ["first:a": "version"])
    }
    store.togglePin("first:a")
    store.sortOrder = "machine"
    #expect(Set(defaults.stringArray(forKey: prefix + ".pins") ?? []) == Set(order))
    #expect(defaults.string(forKey: "bridgeSort") == "machine")
}
