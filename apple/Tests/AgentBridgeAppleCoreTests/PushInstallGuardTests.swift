@testable import AgentBridgeAppleCore
import Foundation
import Security
import Testing

private final class MemoryMarker: PushInstallMarker, @unchecked Sendable {
    var present: Bool
    init(_ present: Bool) { self.present = present }
    func isPresent() -> Bool { present }
    func record() { present = true }
}

/// Logs every store call so a test can see what ran, and in what order.
private final class LoggingStore: PushKeyStore, @unchecked Sendable {
    let inner = InMemoryPushKeyStore()
    var log: [String] = []
    var failRemove = false

    func load(_ name: String) throws -> Data? { log.append("load"); return try inner.load(name) }
    func save(_ data: Data, name: String) throws { log.append("save"); try inner.save(data, name: name) }
    func remove(_ name: String) throws {
        log.append("remove")
        if failRemove { throw PushKeyCustodyError.store }
        try inner.remove(name)
    }

    func names(prefix: String) throws -> [String] { log.append("names"); return try inner.names(prefix: prefix) }
}

private let host = "https://a.example"

@Test func firstLaunchAfterInstallWipesLeftoverPushKeysBeforeAnyCustodyRead() throws {
    let store = LoggingStore()
    _ = try NativePushKeyCustody(store: store).provision(origin: host, accountId: "u1")
    try store.inner.save(Data([1]), name: "stray")
    store.log = []
    let marker = MemoryMarker(false)
    let custody = try PushInstallGuard.open(store: store, marker: marker)
    #expect(store.log.first == "names")
    #expect(!store.log.contains("load") && !store.log.contains("save"))
    #expect(store.log.filter { $0 == "remove" }.count == 3)
    #expect(try store.inner.names(prefix: "").isEmpty)
    #expect(marker.present)
    #expect(custody.binding(origin: host, accountId: "u1") == nil)
}

@Test func laterLaunchesKeepPushKeys() throws {
    let store = InMemoryPushKeyStore()
    let kept = try NativePushKeyCustody(store: store).provision(origin: host, accountId: "u1")
    let custody = try PushInstallGuard.open(store: store, marker: MemoryMarker(true))
    #expect(custody.binding(origin: host, accountId: "u1")?.keyId == kept.keyId)
}

@Test func failedInstallWipeOpensNoCustodyAndRetriesNextLaunch() throws {
    let store = LoggingStore()
    _ = try NativePushKeyCustody(store: store).provision(origin: host, accountId: "u1")
    store.failRemove = true
    let marker = MemoryMarker(false)
    #expect(throws: PushKeyCustodyError.self) { try PushInstallGuard.open(store: store, marker: marker) }
    #expect(!marker.present)
    store.failRemove = false
    let custody = try PushInstallGuard.open(store: store, marker: marker)
    #expect(marker.present)
    #expect(custody.binding(origin: host, accountId: "u1") == nil)
}

@Test func pushKeychainServiceIsSeparateFromIdentitySecrets() {
    #expect(KeychainPushKeyStore.service == "dev.agentbridge.apple.push")
    #expect(DefaultsPushInstallMarker.key.hasPrefix(KeychainPushKeyStore.service))
}

@Test func pushKeychainQueryIsAfterFirstUnlockThisDeviceNonSyncWithInjectedAccessGroup() {
    let query = KeychainPushKeyStore(accessGroup: "TEAM.dev.agentbridge.shared").query(account: "k1")
    #expect(query[kSecAttrService] as? String == KeychainPushKeyStore.service)
    #expect(query[kSecAttrAccessGroup] as? String == "TEAM.dev.agentbridge.shared")
    #expect(query[kSecAttrAccount] as? String == "k1")
    #expect(query[kSecAttrSynchronizable] as? Bool == false)
    #expect(query[kSecUseDataProtectionKeychain] as? Bool == true)
    #expect(KeychainPushKeyStore().query(account: nil)[kSecAttrAccessGroup] == nil)
    let saved = KeychainPushKeyStore.saveAttributes(Data([1]))
    #expect(saved[kSecAttrAccessible] as? String == kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly as String)
}
