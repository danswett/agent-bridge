import Foundation
import Security

/// Push custody items live in their own Keychain service, apart from identity and session secrets,
/// so a wipe of this service never touches BridgeKeychain items.
public struct KeychainPushKeyStore: PushKeyStore {
    public static let service = "dev.agentbridge.apple.push"

    /// The shared access group the A9 notification extension reads from; nil uses the app's default group.
    public let accessGroup: String?

    public init(accessGroup: String? = nil) { self.accessGroup = accessGroup }

    public func load(_ name: String) throws -> Data? {
        var query = self.query(account: name)
        query[kSecReturnData] = true
        query[kSecMatchLimit] = kSecMatchLimitOne
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        if status == errSecItemNotFound { return nil }
        guard status == errSecSuccess, let data = result as? Data else { throw PushKeyCustodyError.store }
        return data
    }

    public func save(_ data: Data, name: String) throws {
        var query = self.query(account: name)
        let changes = Self.saveAttributes(data)
        var status = SecItemUpdate(query as CFDictionary, changes as CFDictionary)
        if status == errSecItemNotFound {
            changes.forEach { query[$0.key] = $0.value }
            status = SecItemAdd(query as CFDictionary, nil)
        }
        guard status == errSecSuccess else { throw PushKeyCustodyError.store }
    }

    public func remove(_ name: String) throws {
        let status = SecItemDelete(query(account: name) as CFDictionary)
        guard status == errSecSuccess || status == errSecItemNotFound else { throw PushKeyCustodyError.store }
    }

    public func names(prefix: String) throws -> [String] {
        var query = self.query(account: nil)
        query[kSecReturnAttributes] = true
        query[kSecMatchLimit] = kSecMatchLimitAll
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        if status == errSecItemNotFound { return [] }
        guard status == errSecSuccess, let items = result as? [[String: Any]] else { throw PushKeyCustodyError.store }
        return items.compactMap { $0[kSecAttrAccount as String] as? String }.filter { $0.hasPrefix(prefix) }.sorted()
    }

    /// Every call targets this service in the data-protection Keychain, never synchronized.
    func query(account: String?) -> [CFString: Any] {
        var query: [CFString: Any] = [kSecClass: kSecClassGenericPassword, kSecAttrService: Self.service,
                                      kSecUseDataProtectionKeychain: true, kSecAttrSynchronizable: false]
        if let accessGroup { query[kSecAttrAccessGroup] = accessGroup }
        if let account { query[kSecAttrAccount] = account }
        return query
    }

    /// Readable after first unlock so the A9 extension can decrypt while the device is locked; never migrates off-device.
    static func saveAttributes(_ data: Data) -> [CFString: Any] {
        [kSecValueData: data, kSecAttrAccessible: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly]
    }
}

/// Records that this installation has started. Keychain items survive an app delete; UserDefaults do not.
public protocol PushInstallMarker: Sendable {
    func isPresent() -> Bool
    func record()
}

public struct DefaultsPushInstallMarker: PushInstallMarker {
    public static let key = "dev.agentbridge.apple.push.installed"

    public init() {}

    public func isPresent() -> Bool { UserDefaults.standard.bool(forKey: Self.key) }
    public func record() { UserDefaults.standard.set(true, forKey: Self.key) }
}

public enum PushInstallGuard {
    /// The only way to open custody. On the first launch after an install it wipes push keys an
    /// earlier install left behind, before any custody read. If the wipe fails it throws and leaves
    /// the marker unset, so no custody opens and the next launch retries.
    public static func open(store: any PushKeyStore, marker: any PushInstallMarker) throws -> NativePushKeyCustody {
        if !marker.isPresent() {
            for name in try store.names(prefix: "") { try store.remove(name) }
            marker.record()
        }
        return NativePushKeyCustody(store: store)
    }
}
