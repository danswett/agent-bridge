import AgentBridgeAppleCore
import Foundation

struct LaunchOffers {
    let direct: BridgeLaunchOptions
    private(set) var transfer: BridgeLaunchOptions?
    private(set) var trustQuestions: [BridgeTrustQuestion]
    private var relayConnection: UUID?

    init?(response: JSONValue) {
        let options = BridgeLaunchOptions(json: response)
        guard options.defaults != nil else { return nil }
        direct = options
        trustQuestions = response["trust"]?.array?.compactMap(BridgeTrustQuestion.init) ?? []
    }

    mutating func receiveRelay(_ response: JSONValue, on connection: UUID) {
        // Copy and Resume always goes through the relay, even when the
        // selected machine also supplied a usable local launch offer.
        let options = BridgeLaunchOptions(json: response)
        guard options.defaults != nil else {
            transfer = nil
            relayConnection = nil
            return
        }
        trustQuestions = response["trust"]?.array?.compactMap(BridgeTrustQuestion.init) ?? trustQuestions
        transfer = options
        relayConnection = connection
    }

    func transferOptions(on connection: UUID) -> BridgeLaunchOptions? {
        connection == relayConnection ? transfer : nil
    }

    static func refreshedTrust(_ question: BridgeTrustQuestion, in response: JSONValue) -> BridgeTrustQuestion? {
        guard BridgeLaunchOptions.validatedDefaults(in: response) != nil,
              let raw = response["trust"]?.array?.first(where: { $0["id"]?.string == question.id }),
              let fresh = BridgeTrustQuestion(json: raw), fresh == question else { return nil }
        return fresh
    }
}
