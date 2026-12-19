import CryptoKit
import Foundation
import Security

/// Choose the Keychain implementation before looking up any item. An access
/// error must never make an existing account or device key appear absent.
public enum BridgeKeychain {
    public enum Store: Sendable {
        case dataProtection
        #if os(macOS)
            case macLogin
        #endif
    }

    public static func load(_ name: String, in store: Store = .dataProtection) throws -> Data? {
        var query = base(name, store)
        query[kSecReturnData] = true
        query[kSecMatchLimit] = kSecMatchLimitOne
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        if status == errSecItemNotFound { return nil }
        guard status == errSecSuccess, let data = result as? Data else { throw failure(status) }
        return data
    }

    public static func save(_ data: Data, name: String, in store: Store = .dataProtection) throws {
        #if os(macOS)
            // Updating a pre-existing login item would retain its original
            // access list. Only ever put a new token into an item we create.
            if store == .macLogin {
                guard try insert(data, name: name, in: store) else {
                    throw RelayError.refused("A sign-in is already saved for this relay. Reconnect to load it.")
                }
                return
            }
        #endif
        let query = base(name, store)
        let changes = values(data, store)
        let status = SecItemUpdate(query as CFDictionary, changes as CFDictionary)
        if status == errSecItemNotFound {
            guard try insert(data, name: name, in: store) else { throw failure(errSecDuplicateItem) }
        } else if status != errSecSuccess {
            throw failure(status)
        }
    }

    /// A second app instance may create the device identity between our read
    /// and write. Only the first writer gets to establish that identity.
    public static func insert(_ data: Data, name: String, in store: Store = .dataProtection) throws -> Bool {
        var item = base(name, store)
        values(data, store).forEach { item[$0.key] = $0.value }
        let status = SecItemAdd(item as CFDictionary, nil)
        if status == errSecDuplicateItem { return false }
        guard status == errSecSuccess else { throw failure(status) }
        return true
    }

    public static func remove(_ name: String, in store: Store = .dataProtection) throws {
        let status = SecItemDelete(base(name, store) as CFDictionary)
        guard status == errSecSuccess || status == errSecItemNotFound else { throw failure(status) }
    }

    static func base(_ name: String, _ store: Store) -> [CFString: Any] {
        switch store {
        case .dataProtection:
            return [kSecClass: kSecClassGenericPassword, kSecAttrService: "dev.agentbridge.apple",
                    kSecAttrAccount: name, kSecUseDataProtectionKeychain: true, kSecAttrSynchronizable: false]
        #if os(macOS)
            case .macLogin:
                // The login Keychain uses the item's default application ACL.
                // Its searchable metadata shouldn't reveal relay addresses or account IDs.
                let tag = Data(SHA256.hash(data: Data(name.utf8))).base64EncodedString()
                return [kSecClass: kSecClassGenericPassword, kSecAttrService: "dev.agentbridge.mac.login",
                        kSecAttrAccount: tag, kSecUseDataProtectionKeychain: false]
        #endif
        }
    }

    static func values(_ data: Data, _ store: Store) -> [CFString: Any] {
        var attributes: [CFString: Any] = [kSecValueData: data]
        if store == .dataProtection {
            attributes[kSecAttrAccessible] = kSecAttrAccessibleWhenUnlockedThisDeviceOnly
        }
        return attributes
    }

    static func failure(_ status: OSStatus) -> RelayError {
        switch status {
        case errSecMissingEntitlement:
            .refused("This build lacks Keychain access. Check the app’s signing and provisioning profile.")
        case errSecInteractionNotAllowed:
            .refused("Keychain access requires interaction. Unlock this device and try again.")
        case errSecAuthFailed, errSecUserCanceled:
            .refused("Keychain access was denied. Try again and allow access when prompted.")
        default:
            .refused("Keychain access failed. Try again.")
        }
    }
}
