#if os(macOS)
    import AgentBridgeAppleCore
    @testable import AgentBridgeClientState
    import Foundation
    import Security
    import Testing

    @MainActor
    struct BridgeCredentialsTests {
        let first = "https://one.example"
        let second = "https://two.example"

        private func account(_ id: String) -> RelayAccount {
            RelayAccount(token: UUID().uuidString, accountId: id, login: "example")
        }

        @Test func savedSignInReadsOnceButAChangedRelayAndReconnectReadFreshAccounts() throws {
            var reads = 0
            var saved = account("first")
            let other = account("second")
            let store = BridgeCredentials(storage: .keychain, loadAccount: { name, _ in
                reads += 1
                return try JSONEncoder().encode(name == "account:\(first)" ? saved : other)
            })
            let lookup = try #require(try store.signInLookup(at: first))
            #expect(try store.account(at: first, reusing: lookup) == saved)
            #expect(reads == 1)
            #expect(try store.account(at: second, reusing: lookup) == other)
            #expect(reads == 2)
            saved = account("replacement")
            #expect(try store.account(at: first) == saved)
            #expect(reads == 3)
        }

        @Test func aDeniedKeychainReadCannotBecomeAMissingLogin() throws {
            let absent = BridgeCredentials(storage: .keychain, loadAccount: { _, _ in nil })
            #expect(try absent.signInLookup(at: first) == nil)
            let denied = BridgeCredentials(storage: .keychain, loadAccount: { _, _ in throw RelayError.disconnected })
            #expect(throws: RelayError.disconnected) { try denied.signInLookup(at: first) }
        }

        @Test func ordinaryBuildsSelectTheLoginKeychainOnlyForExplicitAdHocSignatures() {
            typealias Storage = BridgeCredentials.Storage
            #expect(Storage.forMacSignature(nil) == .keychain)
            #expect(Storage.forMacSignature(0) == .keychain)
            #expect(Storage.forMacSignature(SecCodeSignatureFlags.runtime.rawValue) == .keychain)
            #expect(Storage.forMacSignature(SecCodeSignatureFlags.adhoc.rawValue) == .macLogin)
        }

        @Test func aDevelopmentSignedLocalUpgradeUsesTheSameKeychainAsThePreviousAdHocBuild() {
            typealias Storage = BridgeCredentials.Storage
            let old = Storage.forMacSignature(SecCodeSignatureFlags.adhoc.rawValue)
            let upgraded = Storage.forMacSignature(0, localBuild: true, entitlements: ["com.apple.security.get-task-allow": true])
            #expect(upgraded == .macLogin)
            #expect(upgraded.store == old.store)
            #expect(Storage.forMacSignature(SecCodeSignatureFlags.runtime.rawValue, localBuild: true) == .macLogin)
        }

        @Test func localSettingsNeverRedirectProvisionedOrUnknownSignatures() {
            typealias Storage = BridgeCredentials.Storage
            #expect(Storage.forMacSignature(nil, localBuild: true) == .keychain)
            for key in ["com.apple.application-identifier", "application-identifier", "keychain-access-groups"] {
                #expect(Storage.forMacSignature(0, localBuild: true, entitlements: [key: "fixture"]) == .keychain)
            }
        }

        @Test func aLocalMacUsesPersistentStorageForBothAccountsAndDeviceKeys() {
            #expect(BridgeCredentials.Storage.macLogin.store == .macLogin)
            #expect(BridgeCredentials.Storage.keychain.store == .dataProtection)
            #expect(BridgeCredentials.Storage.temporary.store == nil)
        }

        @Test func aSignInCompletedElsewhereCannotBeOverwrittenByALateResponse() {
            for storage: BridgeCredentials.Storage in [.keychain, .macLogin] {
                var attempts = 0
                let credentials = BridgeCredentials(storage: storage) { _, name, store in
                    attempts += 1
                    #expect(name == "account:\(first)")
                    #expect(store == storage.store)
                    return false
                }
                #expect(throws: RelayError.refused("A sign-in is already saved for this relay. Reconnect to load it.")) {
                    try credentials.save(account("one"), at: first)
                }
                #expect(attempts == 1)
            }
        }

        @Test func aTemporarySignInSurvivesReconnectAndUsesTheSameKeyForSigning() throws {
            let store = BridgeCredentials(storage: .temporary)
            let signedIn = account("one")
            try store.save(signedIn, at: first)
            let initial = try store.identityForConnection(at: first, accountID: signedIn.accountId)
            let restored = try #require(try store.account(at: first))
            #expect(restored.accountId == signedIn.accountId)
            let reconnect = try store.identityForConnection(at: first, accountID: restored.accountId)
            let signing = try #require(try store.identity(at: first, accountID: restored.accountId))
            #expect(initial.deviceID == reconnect.deviceID && initial.deviceID == signing.deviceID)
            try store.save(account("one"), at: first)
            #expect(try store.identity(at: first, accountID: "one")?.deviceID == initial.deviceID)
        }

        @Test func temporaryCredentialsAreIsolatedAcrossOriginsAccountsAndAppLaunches() throws {
            let store = BridgeCredentials(storage: .temporary)
            let fresh = BridgeCredentials(storage: .temporary)
            try store.save(account("one"), at: first)
            let original = try store.identityForConnection(at: first, accountID: "one").deviceID
            #expect(try store.account(at: second) == nil)
            #expect(try fresh.account(at: first) == nil)
            #expect(try fresh.identity(at: first, accountID: "one") == nil)
            try store.save(account("one"), at: second)
            #expect(try store.identityForConnection(at: second, accountID: "one").deviceID != original)
            try store.save(account("two"), at: first)
            #expect(try store.identity(at: first, accountID: "one") == nil)
            #expect(try store.identityForConnection(at: first, accountID: "two").deviceID != original)
            #expect(throws: RelayError.disconnected) { try store.identityForConnection(at: first, accountID: "one") }
        }

        @Test func signOutDiscardsTheTemporaryIdentityAndOnlyTheSelectedRelay() throws {
            let store = BridgeCredentials(storage: .temporary)
            try store.save(account("one"), at: first)
            try store.save(account("one"), at: second)
            let other = try store.identityForConnection(at: second, accountID: "one").deviceID
            try store.signOut(at: first)
            #expect(try store.account(at: first) == nil)
            #expect(try store.identity(at: first, accountID: "one") == nil)
            #expect(try store.identity(at: second, accountID: "one")?.deviceID == other)
        }
    }
#endif
