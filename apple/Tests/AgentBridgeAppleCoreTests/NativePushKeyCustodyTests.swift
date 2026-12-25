@testable import AgentBridgeAppleCore
import Foundation
import Testing

/// Wraps the in-memory store so a test can make one name prefix fail to load (once), save or remove.
private final class FaultyStore: PushKeyStore, @unchecked Sendable {
    let inner = InMemoryPushKeyStore()
    var failSave: String?
    var failRemove: String?
    var failLoadOnce: String?
    /// Runs once, inside the custody call, just before the first save whose name has this prefix.
    var beforeSave: (prefix: String, hook: () -> Void)?

    func load(_ name: String) throws -> Data? {
        if let failLoadOnce, name.hasPrefix(failLoadOnce) {
            self.failLoadOnce = nil
            throw PushKeyCustodyError.store
        }
        return try inner.load(name)
    }

    func save(_ data: Data, name: String) throws {
        if let failSave, name.hasPrefix(failSave) { throw PushKeyCustodyError.store }
        if let pending = beforeSave, name.hasPrefix(pending.prefix) {
            beforeSave = nil
            pending.hook()
        }
        try inner.save(data, name: name)
    }

    func remove(_ name: String) throws {
        if let failRemove, name.hasPrefix(failRemove) { throw PushKeyCustodyError.store }
        try inner.remove(name)
    }

    func names(prefix: String) throws -> [String] { try inner.names(prefix: prefix) }
}

private final class KeyIds: @unchecked Sendable {
    var queue: [Data]
    init(_ queue: [Data]) { self.queue = queue }
    func next() -> Data { queue.isEmpty ? Data((0 ..< 16).map { _ in UInt8.random(in: 0 ... 255) }) : queue.removeFirst() }
}

private let hostA = "https://a.example"
private let hostB = "https://b.example"

@Test func pushKeysAreNeverSharedAcrossAccountsOrHosts() throws {
    let custody = NativePushKeyCustody(store: InMemoryPushKeyStore())
    let one = try custody.provision(origin: hostA, accountId: "u1")
    let two = try custody.provision(origin: hostA, accountId: "u2")
    let three = try custody.provision(origin: hostB, accountId: "u1")
    // A colon split must not alias two owners onto one index.
    let four = try custody.provision(origin: "https://a.example:u1", accountId: "x")
    let five = try custody.provision(origin: "https://a.example", accountId: "u1:x")
    let all = [one, two, three, four, five]
    #expect(Set(all.map(\.keyId)).count == 5)
    #expect(Set(all.map(\.publicKey)).count == 5)
    #expect(Set(all.map(\.authSecret)).count == 5)
    #expect(try custody.provision(origin: hostA, accountId: "u1").keyId == one.keyId)
    #expect(custody.lookup(keyId: two.keyId)?.authSecret == two.authSecret)
    #expect(one.publicKey.count == 65 && one.authSecret.count == 16 && one.keyId.count == 16)
}

@Test func staleKeyIsUnusableAfterRotationEvenWhenItsDeleteFails() throws {
    let store = FaultyStore()
    let custody = NativePushKeyCustody(store: store)
    let old = try custody.provision(origin: hostA, accountId: "u1")
    store.failRemove = "pushkey:"
    let new = try custody.rotate(origin: hostA, accountId: "u1")
    #expect(new.keyId != old.keyId)
    #expect(new.generation == old.generation + 1)
    #expect(try store.load(NativePushKeyCustody.keyName(old.keyId)) != nil)
    #expect(custody.lookup(keyId: old.keyId) == nil)
    #expect(custody.binding(origin: hostA, accountId: "u1")?.keyId == new.keyId)
    store.failRemove = nil
    custody.sweepOrphans()
    #expect(try store.load(NativePushKeyCustody.keyName(old.keyId)) == nil)
    #expect(custody.lookup(keyId: new.keyId)?.keyId == new.keyId)
}

@Test func signOutRemovesOnlyThatAccountsKey() throws {
    let custody = NativePushKeyCustody(store: InMemoryPushKeyStore())
    let one = try custody.provision(origin: hostA, accountId: "u1")
    let two = try custody.provision(origin: hostA, accountId: "u2")
    try custody.remove(origin: hostA, accountId: "u1")
    #expect(custody.binding(origin: hostA, accountId: "u1") == nil)
    #expect(custody.lookup(keyId: one.keyId) == nil)
    #expect(custody.lookup(keyId: two.keyId)?.keyId == two.keyId)
    let again = try custody.provision(origin: hostA, accountId: "u1")
    #expect(again.keyId != one.keyId)
    try custody.removeAll()
    #expect(custody.lookup(keyId: two.keyId) == nil && custody.lookup(keyId: again.keyId) == nil)
}

@Test func withdrawnConsentLeavesNoUsableKeyEvenWhenDeleteFails() throws {
    let store = FaultyStore()
    let custody = NativePushKeyCustody(store: store)
    let key = try custody.provision(origin: hostA, accountId: "u1")
    store.failRemove = "pushkey:"
    try custody.withdrawConsent(origin: hostA, accountId: "u1")
    #expect(throws: PushKeyCustodyError.self) { try custody.rotate(origin: hostA, accountId: "u1") }
    #expect(custody.binding(origin: hostA, accountId: "u1") == nil)
    #expect(custody.lookup(keyId: key.keyId) == nil)
}

@Test func withdrawConsentThrowsWhenTheIndexReadFaults() throws {
    let store = FaultyStore()
    let custody = NativePushKeyCustody(store: store)
    let key = try custody.provision(origin: hostA, accountId: "u1")
    store.failLoadOnce = "pushbind:"
    do {
        try custody.withdrawConsent(origin: hostA, accountId: "u1")
        Issue.record("withdrawConsent reported success on an index read fault")
    } catch {
        #expect(String(describing: error) == "push key custody failed")
    }
    // The fault was one-shot: the binding is still on, so the caller must retry rather than treat it as withdrawn.
    #expect(custody.lookup(keyId: key.keyId)?.keyId == key.keyId)
    store.failLoadOnce = "pushbind:"
    #expect(throws: PushKeyCustodyError.self) { try custody.rotate(origin: hostA, accountId: "u1") }
    #expect(custody.binding(origin: hostA, accountId: "u1")?.keyId == key.keyId)
    try custody.withdrawConsent(origin: hostA, accountId: "u1")
    #expect(custody.binding(origin: hostA, accountId: "u1") == nil)
    #expect(custody.lookup(keyId: key.keyId) == nil)
}

/// A store that calls back into custody during a rotate save is refused: the nested withdraw throws .store
/// without touching the store, so it can never report success that the pending consent:true save overwrites.
@Test(arguments: ["pushkey:", "pushbind:"])
func reentrantWithdrawDuringRotateSaveThrowsAndLeavesTheIndexConsistent(prefix: String) throws {
    let store = FaultyStore()
    let custody = NativePushKeyCustody(store: store)
    let other = NativePushKeyCustody(store: store)
    let old = try custody.provision(origin: hostA, accountId: "u1")
    var nested: (any Error)?
    store.beforeSave = (prefix, {
        do { try other.withdrawConsent(origin: hostA, accountId: "u1") } catch { nested = error }
        other.sweepOrphans()
    })
    let new = try custody.rotate(origin: hostA, accountId: "u1")
    #expect(nested as? PushKeyCustodyError == .store)
    #expect(custody.binding(origin: hostA, accountId: "u1")?.keyId == new.keyId)
    #expect(custody.lookup(keyId: old.keyId) == nil)
    #expect(try store.names(prefix: "pushkey:") == [NativePushKeyCustody.keyName(new.keyId)])
    try custody.withdrawConsent(origin: hostA, accountId: "u1")
    #expect(custody.binding(origin: hostA, accountId: "u1") == nil)
}

@Test func concurrentRotateAndWithdrawNeverLeaveAConsentlessKeyUsable() throws {
    let store = InMemoryPushKeyStore()
    for _ in 0 ..< 50 {
        let first = NativePushKeyCustody(store: store)
        let second = NativePushKeyCustody(store: store)
        _ = try first.provision(origin: hostA, accountId: "u1")
        DispatchQueue.concurrentPerform(iterations: 2) { index in
            if index == 0 {
                _ = try? first.rotate(origin: hostA, accountId: "u1")
            } else {
                #expect((try? second.withdrawConsent(origin: hostA, accountId: "u1")) != nil)
            }
        }
        #expect(first.binding(origin: hostA, accountId: "u1") == nil)
        #expect(try store.names(prefix: "pushkey:").isEmpty)
        try first.removeAll()
    }
}

@Test func malformedRecordsFailClosedAndAreDeleted() throws {
    let store = InMemoryPushKeyStore()
    let custody = NativePushKeyCustody(store: store)
    let key = try custody.provision(origin: hostA, accountId: "u1")
    let index = NativePushKeyCustody.indexName(origin: hostA, accountId: "u1")
    try store.save(Data([1, 2, 3]), name: NativePushKeyCustody.keyName(key.keyId))
    #expect(custody.binding(origin: hostA, accountId: "u1") == nil)
    #expect(custody.lookup(keyId: key.keyId) == nil)
    #expect(try store.load(NativePushKeyCustody.keyName(key.keyId)) == nil)
    try store.save(Data(repeating: 9, count: 26), name: index)
    #expect(custody.binding(origin: hostA, accountId: "u1") == nil)
    #expect(try store.load(index) == nil)
    let fresh = try custody.provision(origin: hostA, accountId: "u1")
    #expect(custody.lookup(keyId: fresh.keyId)?.keyId == fresh.keyId)
}

@Test func failedSaveLeavesNoNewBinding() throws {
    let store = FaultyStore()
    let custody = NativePushKeyCustody(store: store)
    store.failSave = "pushbind:"
    #expect(throws: PushKeyCustodyError.self) { try custody.provision(origin: hostA, accountId: "u1") }
    #expect(custody.binding(origin: hostA, accountId: "u1") == nil)
    #expect(try store.names(prefix: "pushkey:").isEmpty)
    store.failSave = nil
    let old = try custody.provision(origin: hostA, accountId: "u1")
    store.failSave = "pushkey:"
    #expect(throws: PushKeyCustodyError.self) { try custody.rotate(origin: hostA, accountId: "u1") }
    #expect(custody.binding(origin: hostA, accountId: "u1")?.keyId == old.keyId)
    store.failSave = "pushbind:"
    #expect(throws: PushKeyCustodyError.self) { try custody.rotate(origin: hostA, accountId: "u1") }
    #expect(custody.binding(origin: hostA, accountId: "u1")?.keyId == old.keyId)
    #expect(try store.names(prefix: "pushkey:") == [NativePushKeyCustody.keyName(old.keyId)])
}

@Test func pushKeyMaterialNeverAppearsInDescriptions() throws {
    let custody = NativePushKeyCustody(store: InMemoryPushKeyStore())
    let key = try custody.provision(origin: hostA, accountId: "u1")
    var dumped = ""
    dump(key, to: &dumped)
    let shown = [String(describing: key), String(reflecting: key), key.description, key.debugDescription, dumped,
                 String(describing: PushKeyCustodyError.store), String(reflecting: PushKeyCustodyError.malformed)]
    let secrets = [key.keyId, key.authSecret, key.privateKey.rawRepresentation, key.publicKey].flatMap { bytes in
        [bytes.map { String(format: "%02x", $0) }.joined(), bytes.base64EncodedString(), BridgeBase64URL.encode(bytes)]
    }
    for text in shown {
        for secret in secrets { #expect(!text.contains(secret)) }
        #expect(!text.contains("u1") && !text.contains("a.example"))
    }
}

@Test func keyIdCollisionNeverOverwritesAnotherBinding() throws {
    let same = Data(repeating: 7, count: 16)
    let ids = KeyIds([same, same, Data(repeating: 8, count: 16)])
    let custody = NativePushKeyCustody(store: InMemoryPushKeyStore(), newKeyId: { ids.next() })
    let one = try custody.provision(origin: hostA, accountId: "u1")
    let two = try custody.provision(origin: hostA, accountId: "u2")
    #expect(one.keyId == same && two.keyId == Data(repeating: 8, count: 16))
    #expect(custody.lookup(keyId: same)?.authSecret == one.authSecret)
    let stuck = NativePushKeyCustody(store: InMemoryPushKeyStore(), newKeyId: { same })
    _ = try stuck.provision(origin: hostA, accountId: "u1")
    #expect(throws: PushKeyCustodyError.self) { try stuck.provision(origin: hostA, accountId: "u2") }
}
