@testable import AgentBridgeClientState
import Foundation
import Testing

@Test func dictationSurvivesACaretFromThePreviousDraftAfterSendingOrReplacingIt() {
    let old = "a longer draft"
    let caret = old.endIndex ..< old.endIndex
    let selected = old.startIndex ..< old.endIndex
    for range in [caret, selected] {
        #expect(DictationInsertion(text: "", editorSelection: range).applying("Hello", to: "")?.text == "Hello")
        #expect(DictationInsertion(text: "Short", editorSelection: range).applying("reply", to: "Short")?.text == "Short reply")
    }
    let invalid = old.index(after: old.startIndex)
    let emoji = "🌎"
    let insertion = DictationInsertion(text: emoji, editorSelection: invalid ..< invalid)
    #expect(insertion.applying("Hello", to: emoji)?.text == "🌎 Hello")
}

@Test func dictationStillReplacesAValidEditorSelectionBesideEmoji() throws {
    let draft = "🌎 edit that."
    let selection = try #require(draft.range(of: "that"))
    let insertion = DictationInsertion(text: draft, editorSelection: selection)
    #expect(insertion.applying("this", to: draft)?.text == "🌎 edit this.")
}

@Test func dictationAppendsWithoutDoublingSpacesOrSeparatingPunctuation() throws {
    for (draft, speech, expected) in [
        ("", "  Hello  ", "Hello"),
        ("Hello,", "world", "Hello, world"),
        ("Hello ", "world", "Hello world"),
        ("Hello", "!", "Hello!"),
        ("Next\n", "line", "Next\nline"),
    ] {
        let result = try #require(DictationInsertion(text: draft).applying(speech, to: draft))
        #expect(result.text == expected)
        #expect(result.caret == NSRange(location: expected.utf16.count, length: 0))
    }
}

@Test func dictationInsertsBetweenWordsAndRespectsSurroundingBrackets() throws {
    let insert = DictationInsertion(text: "Runchecks", selection: NSRange(location: 3, length: 0))
    let result = try #require(insert.applying("all", to: "Runchecks"))
    #expect(result.text == "Run all checks")
    #expect(result.caret == NSRange(location: 8, length: 0))
    let bracketed = DictationInsertion(text: "()", selection: NSRange(location: 1, length: 0))
    #expect(bracketed.applying("note", to: "()")?.text == "(note)")
}

@Test func dictationReplacesOnlyTheSelectedTextAndReturnsACocoaCaret() throws {
    let draft = "👩🏽‍💻 review this."
    let insertion = DictationInsertion(text: draft, selection: (draft as NSString).range(of: "this"))
    let result = try #require(insertion.applying("the 🦊", to: draft))
    #expect(result.text == "👩🏽‍💻 review the 🦊.")
    #expect(result.caret == NSRange(location: "👩🏽‍💻 review the 🦊".utf16.count, length: 0))
}

@Test func dictationLeavesEditedDraftsAndEmptyTranscriptsAlone() {
    let insertion = DictationInsertion(text: "café")
    #expect(insertion.applying("please", to: "cafe\u{301}") == nil)
    #expect(insertion.applying("please", to: "café today") == nil)
    #expect(insertion.applying(" \n\t", to: "café") == nil)
}

@Test func dictationRejectsOutOfBoundsSelectionsAndSplitCharacters() {
    for (draft, location, length) in [
        ("🦊", 1, 0), ("👩🏽‍💻", 2, 0), ("e\u{301}", 0, 1), ("\r\n", 1, 0),
        ("abc", NSNotFound, 0), ("abc", 1, Int.max), ("abc", -1, 1), ("abc", 1, -1),
    ] {
        let insertion = DictationInsertion(text: draft, selection: NSRange(location: location, length: length))
        #expect(insertion.applying("test", to: draft) == nil)
    }
}
