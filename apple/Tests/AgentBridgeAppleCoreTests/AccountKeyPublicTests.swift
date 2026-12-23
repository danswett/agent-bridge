import AgentBridgeAppleCore
import Foundation
import Testing

/// Without @testable: a caller outside the module can build the wrap context AccountKey.wrap and unwrap take (#8259 review).
@Test func aWrapContextCanBeBuiltOutsideTheModule() {
    let key = AccountKeyContext(account: "1", generation: String(repeating: "0", count: 32), epoch: String(repeating: "1", count: 32))
    let context = AccountKeyWrapContext(key: key, recipient: String(repeating: "2", count: 32), add: String(repeating: "3", count: 64), manifestHash: String(repeating: "4", count: 64))
    #expect(context.key == key && context.recipient.count == 32 && context.add.count == 64 && context.manifestHash.count == 64)
}
