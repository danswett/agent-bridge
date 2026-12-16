import AgentBridgeAppleCore
import Testing

@Test func approvalPreservesFencesLinksAndSpacingThatMarkdownWouldConsume() {
    let source = "```sh\n\t**literal** [label](target)  \n```\n"
    let value = ApprovalPresentation(source)
    #expect(value.text == source)
    #expect(!value.hasHidden)
    #expect(!value.hasRightToLeft)
    #expect(!value.hasPowerShellLookAlikes)
    #expect(BridgeMarkdownDocument(source).blocks.first?.kind == .code("\t**literal** [label](target)  "))
}

@Test func approvalNotesUseOriginalLineEndingsAndRevealBareReturns() {
    let pair = ApprovalPresentation("a\r\nb")
    #expect(pair.text == "a\nb")
    #expect(pair.hasHidden)
    #expect(ApprovalPresentation("a\rb\r").text == #"a\u000Db\u000D"#)
    #expect(ApprovalPresentation("a\r\r\n\n").text == "a\\u000D\n\n")
}

@Test func approvalRevealsBlankBasesAndIgnorablesButKeepsAccentsAndTabs() {
    let value = ApprovalPresentation("\u{301}\u{302} e\u{301}\t\u{300}＃\u{A0}\u{2800}\u{200B}\u{FE0F}\u{2028}\u{E0100}")
    #expect(value.text == "\\u0301\\u0302 e\u{301}\t\\u0300＃\\u00A0\\u2800\\u200B\\uFE0F\\u2028\\u{E0100}")
    #expect(value.hasHidden)
    #expect(!value.hasRightToLeft)
}

@Test func approvalSeparatesDirectionControlsLettersAndPowerShellNotes() {
    let letters = ApprovalPresentation("א#;ב")
    #expect(letters.text == #"\u05D0#;\u05D1"#)
    #expect(letters.hasRightToLeft)
    #expect(!letters.hasHidden)
    let mixed = ApprovalPresentation("\u{2067}א\u{2069} ‘x’—")
    #expect(mixed.text == #"\u2067\u05D0\u2069 ‘x’—"#)
    #expect(mixed.hasHidden && mixed.hasRightToLeft && mixed.hasPowerShellLookAlikes)
    #expect(!ApprovalPresentation("…−").hasPowerShellLookAlikes)
}
