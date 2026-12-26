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

@Test func approvalWarnsAboutHostEscapesWithoutExpandingThemInTheCard() {
    let source = #"a\u200Bdef\u000D \u05d0 \u{1EE00} \u{E0100}"#
    let card = ApprovalPresentation(source)
    #expect(card.hasHidden && card.hasRightToLeft)
    #expect(!card.hasPowerShellLookAlikes)
    #expect(card.text.utf8.elementsEqual(source.utf8))
    #expect(ApprovalPresentation(#"\u000D"#).hasHidden)
    #expect(ApprovalPresentation(#"\u{E0100}"#).hasHidden)
    #expect(ApprovalPresentation(#"\u{1EE00}"#).hasRightToLeft)
}

@Test func approvalChecksEscapedMarksInContextAndLeavesPrintableEscapesAlone() {
    #expect(ApprovalPresentation(#"\u0301"#).hasHidden)
    #expect(ApprovalPresentation(#" \u0301\u0302"#).hasHidden)
    let literal = #"e\u0301 \u0041 \u2014 \u{1f600} \u0009 \u000a"#
    let card = ApprovalPresentation(literal)
    #expect(!card.hasHidden && !card.hasRightToLeft && !card.hasPowerShellLookAlikes)
    #expect(card.text == literal)
    let mixed = ApprovalPresentation("\\u05D0\u{202E}—")
    #expect(mixed.hasHidden && mixed.hasRightToLeft && mixed.hasPowerShellLookAlikes)
    #expect(mixed.text == #"\u05D0\u202E—"#)
}

@Test func approvalHandlesSurrogatePairsAndContinuesAfterMalformedEscapes() {
    let pair = ApprovalPresentation(#"\uD83B\uDE00"#)
    #expect(pair.hasRightToLeft && !pair.hasHidden)
    #expect(pair.text == #"\uD83B\uDE00"#)
    #expect(ApprovalPresentation(#"\uD800"#).hasHidden)
    let bad = #"\u123 \u{} \u{110000} \u{000200B} \u{zz} \U05D0 \u{200B"#
    let plain = ApprovalPresentation(bad)
    #expect(plain.text == bad && !plain.hasHidden && !plain.hasRightToLeft)
    #expect(ApprovalPresentation(bad + #"\u2067"#).hasHidden)
}

@Test func approvalShowsAFallbackOnlyWhenTheMessageIsAbsent() {
    #expect(ApprovalPresentation("").text == "No approval message was provided.")
    #expect(ApprovalPresentation("  ").text == "  ")
}

@Test func approvalKeepsRawMarksOnTheLastVisibleDigitOfAnEscapedSpace() {
    let source = #"\u00A0"# + "\u{301}\u{302}"
    let card = ApprovalPresentation(source)
    #expect(card.hasHidden)
    #expect(card.text.utf8.elementsEqual(source.utf8))
}
