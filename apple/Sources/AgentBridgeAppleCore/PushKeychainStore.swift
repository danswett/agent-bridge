import Foundation
import Security

/// Push custody items live in their own Keychain service, apart from identity and session secrets,
/// so a wipe of this service never touches BridgeKeychain items.
public struct KeychainPushKeyStore: PushKeyStore {
    public static let service = "dev.agentbridge.apple.push"

    public init() {}

    public func load(_ name: String) throws -> Data? {
        var query = Self.base()
        query[kSecAttrAccount] = name
        query[kSecReturnData] = true
        query[kSecMatchLimit] = kSecMatchLimitOne
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        if status == errSecItemNotFound { return nil }
        guard status == errSecSuccess, let data = result as? Data else { throw PushKeyCustodyError.store }
        return data
    }

    public func save(_ data: Data, name: String) throws {
        var query = Self.base()
        query[kSecAttrAccount] = name
        let changes: [CFString: Any] = [kSecValueData: data, kSecAttrAccessible: kSecAttrAccessibleWhenUnlockedThisDeviceOnly]
        var status = SecItemUpdate(query as CFDictionary, changes as CFDictionary)
        if status == errSecItemNotFound {
            changes.forEach { query[$0.key] = $0.value }
            status = SecItemAdd(query as CFDictionary, nil)
        }
        guard status == errSecSuccess else { throw PushKeyCustodyError.store }
    }

    public func remove(_ name: String) throws {
        var query = Self.base()
        query[kSecAttrAccount] = name
        let status = SecItemDelete(query as CFDictionary)
        guard status == errSecSuccess || status == errSecItemNotFound else { throw PushKeyCustodyError.store }
    }

    public func names(prefix: String) throws -> [String] {
        var query = Self.base()
        query[kSecReturnAttributes] = true
        query[kSecMatchLimit] = kSecMatchLimitAll
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        if status == errSecItemNotFound { return [] }
        guard status == errSecSuccess, let items = result as? [[String: Any]] else { throw PushKeyCustodyError.store }
        return items.compactMap { $0[kSecAttrAccount as String] as? String }.filter { $0.hasPrefix(prefix) }.sorted()
    }

    private static func base() -> [CFString: Any] {
        [kSecClass: kSecClassGenericPassword, kSecAttrService: service,
         kSecUseDataProtectionKeychain: true, kSecAttrSynchronizable: false]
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
