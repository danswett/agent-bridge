@testable import AgentBridgeAppleCore
import Foundation
import Testing

// Case for case with tests/AgentBridge.App.Tests/GroupTests.cs and pwa/test/unit/session-groups.test.mjs
// and groups.test.mjs, as far as the A2 core goes.

/// Rows a, b, c... newest first, so a new order lists them in that order.
private func rows(_ ids: String...) -> [SessionOrderEntry] {
    ids.enumerated().map { index, id in
        let fields: [String: JSONValue] = [
            "id": .string(id), "updatedAt": .string(String(format: "2026-11-01T12:%02d:00.000Z", 50 - index)),
        ]
        return SessionOrderEntry(machine: "local", session: BridgeSession(json: .object(fields))!)
    }
}

private func gKey(_ id: String) -> String {
    SessionOrder.key(machine: "local", session: id)
}

private func shown(_ list: [SessionOrderEntry]) -> [String] {
    list.map(\.session.id)
}

private final class GroupStore: SessionOrderStorage {
    var values: [String: String] = [:]
    var kept: String? { values[SessionOrder.storageKey] }
    func load(_ key: String) throws -> String? { values[key] }
    func save(_ value: String, forKey key: String) throws { values[key] = value }
    func record() throws -> [String: Any] {
        try JSONSerialization.jsonObject(with: Data((kept ?? "").utf8)) as? [String: Any] ?? [:]
    }
}

@Test func groupNamesAreRefusedWhenBlankReservedOrLong() {
    let order = SessionOrder()
    for name in ["", "  ", "Pinned", "sessions", "ENDED", String(repeating: "x", count: 41)] {
        #expect(throws: SessionGroupError.self) { try order.createGroup(name) }
    }
    #expect(order.groups.isEmpty)
    #expect((try? order.validateGroupName(String(repeating: "😀", count: 40))) != nil)
}

@Test func groupNamesTheRecordWouldRefuseAreNeverWritten() throws {
    let order = SessionOrder()
    for name in ["a\u{0}b", "Tab\there", "a\u{7F}b", "a\u{85}b"] {
        #expect(throws: SessionGroupError.nameCharacters) { try order.createGroup(name) }
    }
    #expect(order.groups.isEmpty)
    let work = try order.createGroup("\u{FEFF}\u{3000}Work\u{2029}\u{FEFF}")
    #expect(order.groups == [SessionGroup(id: work, name: "Work")])
    #expect(throws: SessionGroupError.nameCharacters) { try order.renameGroup(work, to: "W\u{1B}ork") }
    #expect(order.groups == [SessionGroup(id: work, name: "Work")])
}

// The S6v entry cases from pwa/test/unit/groups.test.mjs (#8270); a lone surrogate can't be a Swift String.
@Test func groupNamesRefuseControlsAtEitherEndLikeThePWA() throws {
    let order = SessionOrder()
    for name in ["a\nb", "tab\there", "x\u{0}", "nel\u{85}", "\u{85}nel", "del\u{7F}", "a\u{7}b", "b\u{9F}c"] {
        #expect(throws: SessionGroupError.nameCharacters) { try order.createGroup(name) }
    }
    #expect(order.groups.isEmpty)
    #expect(try order.validateGroupName("\u{FEFF}\u{A0}Ops\u{3000}") == "Ops")
}

@Test func groupNamesAreTrimmedUniqueAndCapped() throws {
    let order = SessionOrder()
    let work = try order.createGroup(" Work ")
    #expect(order.groups == [SessionGroup(id: work, name: "Work")])
    #expect(throws: SessionGroupError.nameTaken) { try order.createGroup("work") }
    #expect(throws: SessionGroupError.nameTaken) { try order.renameGroup(work, to: "Ended") }
    try order.renameGroup(work, to: "WORK")
    for index in 1 ... 31 {
        try order.createGroup("Group \(index)")
    }
    #expect(throws: SessionGroupError.tooManyGroups) { try order.createGroup("Extra") }
    #expect(throws: SessionGroupError.nameTaken) { try order.renameGroup(work, to: "group 1") }
    try order.deleteGroup(work)
    try order.createGroup("Replacement")
    #expect(order.groups.count == 32)
    #expect(order.groups.last?.name == "Replacement")
}

@Test func membershipsAndGroupOrderSurviveAReload() throws {
    let store = GroupStore()
    let order = SessionOrder(storage: store)
    _ = order.arrange(rows("a", "b", "c"))
    let ids = try ["Zeta", "Alpha", "Mid"].map { try order.createGroup($0) }
    try order.setGroup(gKey("a"), ids[1])
    try order.setGroup(gKey("c"), ids[1])
    #expect(throws: SessionGroupError.noSuchGroup) { try order.setGroup(gKey("b"), "missing") }
    let again = SessionOrder(storage: store)
    #expect(again.groups.map(\.name) == ["Zeta", "Alpha", "Mid"])
    #expect(again.groupOf(gKey("a")) == ids[1] && again.groupOf(gKey("b")) == nil)
    #expect(shown(again.arrange(rows("a", "b", "c")).sessions) == ["c", "a", "b"])
    #expect(again.groupCounts() == [ids[0]: 0, ids[1]: 2, ids[2]: 0])
}

@Test func rowsMoveWithinTheirGroupAndADropJoinsTheTargetsGroup() throws {
    let order = SessionOrder()
    let list = rows("a", "b", "c", "d", "e")
    _ = order.arrange(list)
    let group = try order.createGroup("A")
    for id in ["b", "a"] {
        try order.setGroup(gKey(id), group)
    }
    _ = order.arrange(list)
    #expect(order.canMove(gKey("a"), by: 1) && !order.canMove(gKey("a"), by: -1))
    #expect(order.move(gKey("d"), by: 1))
    #expect(shown(order.arrange(list).sessions) == ["a", "b", "c", "e", "d"])
    #expect(order.place(gKey("c"), near: gKey("a")))
    #expect(order.groupOf(gKey("c")) == group)
    #expect(shown(order.arrange(list).sessions) == ["c", "a", "b", "e", "d"])
    order.setPinned(gKey("a"), true)
    _ = order.arrange(list)
    #expect(order.place(gKey("c"), near: gKey("a")))
    #expect(order.isPinned(gKey("c")))
}

@Test func registersKeepTheirCountersAndThePwaShape() throws {
    let store = GroupStore()
    store.values[SessionOrder.storageKey] = #"""
    {"sort":"yours","pinned":[],"order":[],"groupRecords":{
    "groups":{"g":{"value":"G","counter":90,"deviceTag":"0A1b2c3d"},"blank":{"value":" ","counter":1,"deviceTag":"01"}},
    "membership":{"m":{"value":"blank","counter":3,"deviceTag":"01"},"n":{"value":"g","counter":100,"deviceTag":"02"}}}}
    """#
    let order = SessionOrder(storage: store)
    #expect(order.groups == [SessionGroup(id: "g", name: "G")])
    #expect(order.groupOf("m") == nil && order.groupOf("n") == "g")
    try order.renameGroup("g", to: "H")
    try order.setGroup("n", nil)
    let records = try #require(store.record()["groupRecords"] as? [String: [String: [String: Any]]])
    let group = try #require(records["groups"]?["g"])
    let member = try #require(records["membership"]?["n"])
    #expect(Set(group.keys) == ["counter", "deviceTag", "value"] && group["counter"] as? Int == 101)
    #expect(member["value"] is NSNull && member["counter"] as? Int == 102)
    #expect(group["deviceTag"] as? String == member["deviceTag"] as? String)
    #expect(records["groups"]?["blank"] == nil)
}

@Test func groupsKeepTheirStoredOrderWhenAnEarlierFieldNamesTheSameKey() {
    let store = GroupStore()
    store.values[SessionOrder.storageKey] = #"""
    {"groupListed":{"a":1},"sort":"yours","pinned":[],"order":[],"groupRecords":{"groups":{
    "b":{"value":"B","counter":1,"deviceTag":"01"},"a":{"value":"A","counter":2,"deviceTag":"01"}}}}
    """#
    #expect(SessionOrder(storage: store).groups.map(\.id) == ["b", "a"])
}

@Test func deletingAGroupLiftsItsRowsAndLeavesADatedTombstone() throws {
    let store = GroupStore()
    let order = SessionOrder(storage: store) { Date(timeIntervalSince1970: 69 * 86400 + 5) }
    _ = order.arrange(rows("a", "b", "c", "d"))
    let group = try order.createGroup("G")
    for id in ["c", "b", "d"] {
        try order.setGroup(gKey(id), group)
    }
    order.setPinned(gKey("d"), true)
    try order.setGroupCollapsed(group, true)
    #expect(SessionOrder(storage: store).isGroupCollapsed(group))
    let registers = try JSONSerialization.data(withJSONObject: store.record()["groupRecords"] ?? [String: Any]())
    #expect(!String(decoding: registers, as: UTF8.self).contains("collapsed"))
    let list = rows("e", "a", "b", "c", "d")
    _ = order.arrange(list)
    try order.deleteGroup(group)
    let shownNow = order.arrange(list)
    #expect(shown(shownNow.sessions) == ["b", "c", "e", "a"] && shown(shownNow.pinned) == ["d"])
    #expect(!order.isGroupCollapsed(group) && order.groupOf(gKey("d")) == nil)
    try SessionOrder(storage: store).createGroup("Next")
    let records = try #require(store.record()["groupRecords"] as? [String: [String: [String: Any]]])
    let tombstone = try #require(records["groups"]?[group])
    #expect(Set(tombstone.keys) == ["counter", "day", "deviceTag", "tombstone"] && tombstone["day"] as? Int == 69)
    #expect(try store.record()["collapsedGroups"] as? [String] == [])
}
