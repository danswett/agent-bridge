@testable import AgentBridgeAppleCore
import Foundation
import Security
import Testing

@Test func provisionedClientsKeepExistingDeviceOnlyKeychainItems() {
    let name = "account:https://example.invalid"
    let query = BridgeKeychain.base(name, .dataProtection)
    #expect(query[kSecAttrService] as? String == "dev.agentbridge.apple")
    #expect(query[kSecAttrAccount] as? String == name)
    #expect(query[kSecUseDataProtectionKeychain] as? Bool == true)
    #expect(query[kSecAttrSynchronizable] as? Bool == false)
    let attributes = BridgeKeychain.values(Data(), .dataProtection)
    #expect(attributes[kSecAttrAccessible] as? String == kSecAttrAccessibleWhenUnlockedThisDeviceOnly as String)
}

#if os(macOS)
    @Test func loginKeychainItemsAreStableAndSeparateAcrossRelaysAndAccounts() throws {
        let names = ["account:https://one.invalid", "account:https://two.invalid",
                     "identity:https://one.invalid:abc", "identity:https://one.invalid:def",
                     "identity:https://two.invalid:abc"]
        var tags = Set<String>()
        for name in names {
            let query = BridgeKeychain.base(name, .macLogin)
            #expect(query[kSecAttrService] as? String == "dev.agentbridge.mac.login")
            #expect(query[kSecUseDataProtectionKeychain] as? Bool == false)
            #expect(query[kSecAttrSynchronizable] == nil)
            let tag = try #require(query[kSecAttrAccount] as? String)
            #expect(!tag.contains("invalid"))
            #expect(BridgeKeychain.base(name, .macLogin)[kSecAttrAccount] as? String == tag)
            tags.insert(tag)
        }
        #expect(tags.count == names.count)
        #expect(BridgeKeychain.values(Data(), .macLogin)[kSecAttrAccessible] == nil)
    }
#endif
