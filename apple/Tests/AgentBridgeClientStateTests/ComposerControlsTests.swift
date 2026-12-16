@testable import AgentBridgeClientState
import Testing

@Test func composerControlsRespectTransparencyAndContrastIndependently() {
    #expect(ComposerControls.usesGlass(reduceTransparency: false, increasedContrast: false))
    #expect(!ComposerControls.usesGlass(reduceTransparency: true, increasedContrast: false))
    #expect(!ComposerControls.usesGlass(reduceTransparency: false, increasedContrast: true))
    #expect(!ComposerControls.usesGlass(reduceTransparency: true, increasedContrast: true))
}

@Test func composerControlsSizeAttachmentTargetsForTheInputDevice() {
    #if os(iOS)
        #expect(ComposerControls.attachmentTarget >= 44)
    #else
        #expect(ComposerControls.attachmentTarget == 32)
    #endif
}
