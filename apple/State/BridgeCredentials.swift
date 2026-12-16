import AgentBridgeAppleCore
import Foundation
#if os(macOS)
    import Security
#endif

/// The relay handshake and signed commands must use the same identity. Choose
/// storage once, before sign-in. A locked or failing Keychain must never rotate it.
@MainActor
final class BridgeCredentials {
    enum Storage {
        case keychain, temporary
        #if os(macOS)
            case macLogin
        #endif

        var store: BridgeKeychain.Store? {
            switch self {
            case .keychain: .dataProtection
            case .temporary: nil
            #if os(macOS)
                case .macLogin: .macLogin
            #endif
            }
        }

        static var current: Self {
            #if DEBUG
                if CommandLine.arguments.contains("--ui-fixture") { return .temporary }
            #endif
            #if os(macOS)
                var code: SecCode?
                var binary: SecStaticCode?
                var info: CFDictionary?
                guard SecCodeCopySelf([], &code) == errSecSuccess, let code,
                      SecCodeCopyStaticCode(code, [], &binary) == errSecSuccess, let binary,
                      SecCodeCopySigningInformation(binary, [], &info) == errSecSuccess, let info
                else { return .keychain }
                let signature = info as NSDictionary
                let flags = signature[kSecCodeInfoFlags] as? UInt32
                #if AGENT_BRIDGE_LOCAL_MAC
                    let entitlements = signature[kSecCodeInfoEntitlementsDict] as? [String: Any] ?? [:]
                    return forMacSignature(flags, localBuild: true, entitlements: entitlements)
                #else
                    return forMacSignature(flags)
                #endif
            #else
                return .keychain
            #endif
        }

        #if os(macOS)
            static func forMacSignature(_ flags: UInt32?, localBuild: Bool = false, entitlements: [String: Any] = [:]) -> Self {
                guard let flags else { return .keychain }
                if SecCodeSignatureFlags(rawValue: flags).contains(.adhoc) { return .macLogin }
                // Development signing gives successive builds a common identity.
                // Only a profile grants access to the data protection Keychain.
                let grants = ["com.apple.application-identifier", "application-identifier", "keychain-access-groups"]
                if localBuild, !grants.contains(where: { entitlements[$0] != nil }) { return .macLogin }
                return .keychain
            }
        #endif
    }

    /// Passed directly from Sign In into connect on the same main-actor turn.
    /// Never keep this value on the store or reuse it after a suspension.
    struct SignInLookup {
        fileprivate let origin: String
        fileprivate let account: RelayAccount
    }

    typealias Load = (String, BridgeKeychain.Store) throws -> Data?
    private let loadAccount: Load
    typealias Insert = (Data, String, BridgeKeychain.Store) throws -> Bool
    let storage: Storage
    private let insert: Insert
    private var sessions: [String: (account: RelayAccount, identity: NoiseKeyPair)] = [:]

    init(storage: Storage = .current, insert: @escaping Insert = BridgeKeychain.insert,
         loadAccount: @escaping Load = BridgeKeychain.load)
    {
        self.loadAccount = loadAccount
        self.storage = storage
        self.insert = insert
    }

    func signInLookup(at origin: String) throws -> SignInLookup? {
        try account(at: origin).map { SignInLookup(origin: origin, account: $0) }
    }

    func account(at origin: String, reusing lookup: SignInLookup? = nil) throws -> RelayAccount? {
        if let lookup, lookup.origin == origin { return lookup.account }
        guard let store = storage.store else { return sessions[origin]?.account }
        guard let data = try loadAccount("account:\(origin)", store) else { return nil }
        return try JSONDecoder().decode(RelayAccount.self, from: data)
    }

    func save(_ account: RelayAccount, at origin: String) throws {
        if let store = storage.store {
            // Another window may finish signing in while GitHub is open.
            guard try insert(JSONEncoder().encode(account), "account:\(origin)", store) else {
                throw RelayError.refused("A sign-in is already saved for this relay. Reconnect to load it.")
            }
        } else {
            let existing = sessions[origin]
            let identity = existing?.account.accountId == account.accountId ? existing?.identity : nil
            sessions[origin] = (account, identity ?? NoiseKeyPair())
        }
    }

    func signOut(at origin: String) throws {
        if let store = storage.store {
            try BridgeKeychain.remove("account:\(origin)", in: store)
        } else {
            sessions.removeValue(forKey: origin)
        }
    }

    func identity(at origin: String, accountID: String) throws -> NoiseKeyPair? {
        guard let store = storage.store else {
            guard let session = sessions[origin], session.account.accountId == accountID else { return nil }
            return session.identity
        }
        guard let data = try BridgeKeychain.load("identity:\(origin):\(accountID)", in: store) else { return nil }
        return try NoiseKeyPair(rawRepresentation: data)
    }

    func identityForConnection(at origin: String, accountID: String) throws -> NoiseKeyPair {
        if let existing = try identity(at: origin, accountID: accountID) { return existing }
        guard let store = storage.store else { throw RelayError.disconnected }
        let fresh = NoiseKeyPair()
        if try insert(fresh.rawRepresentation, "identity:\(origin):\(accountID)", store) {
            return fresh
        }
        guard let saved = try identity(at: origin, accountID: accountID) else { throw RelayError.disconnected }
        return saved
    }
}
