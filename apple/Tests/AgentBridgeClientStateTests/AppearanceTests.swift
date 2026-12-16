@testable import AgentBridgeClientState
import SwiftUI
import Testing

@Test func appearanceDefaultsToTheSystemIfMissingOrUnknown() {
    for value in ["", "automatic", "unknown", "system"] {
        #expect(AppAppearance.saved(value).scheme == nil)
    }
}

@Test func appearanceChoicesRoundTripWithoutChangingDeviceSettings() {
    #expect(AppAppearance.saved("light").scheme == .light)
    #expect(AppAppearance.saved("dark").scheme == .dark)
    for choice in AppAppearance.allCases {
        #expect(AppAppearance.saved(choice.rawValue) == choice)
    }
}
