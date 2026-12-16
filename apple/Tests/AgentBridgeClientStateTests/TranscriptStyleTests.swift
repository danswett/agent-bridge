@testable import AgentBridgeClientState
import SwiftUI
import Testing

@Test func transcriptStyleMissingOrOldChoicesKeepSystemProseAndOriginalSpacing() {
    for raw in ["", "system", "unrecognized"] {
        let style = TranscriptStyle(savedFace: raw, extraSpacing: false)
        #expect(style.face.design == .default)
        #expect(style.lineSpacing == 4)
    }
}

@Test func transcriptStyleAdjustsSpacingIndependentlyOfTheSelectedTypeface() {
    for (raw, design) in [("rounded", Font.Design.rounded), ("serif", .serif)] {
        let normal = TranscriptStyle(savedFace: raw, extraSpacing: false)
        let relaxed = TranscriptStyle(savedFace: raw, extraSpacing: true)
        #expect(normal.face.design == design)
        #expect(relaxed.face == normal.face)
        #expect(relaxed.lineSpacing == 8)
        #expect(normal.lineSpacing == 4)
    }
    #expect(TranscriptStyle.faceKey != TranscriptStyle.spacingKey)
    #expect(TranscriptStyle.faceKey != AppAppearance.preference)
}
