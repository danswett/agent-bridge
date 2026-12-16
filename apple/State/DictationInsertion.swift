import Foundation

struct DictationInsertion: Sendable {
    private let draft: String
    private let selection: NSRange

    init(text: String, selection: NSRange? = nil) {
        draft = text
        self.selection = selection ?? NSRange(location: text.utf16.count, length: 0)
    }

    /// SwiftUI can publish the new draft before updating TextSelection. Converting
    /// indices from the previous string directly to NSRange can trap in UTF16View.
    init(text: String, editorSelection: Range<String.Index>?) {
        func boundary(_ index: String.Index) -> String.Index? {
            if index == text.endIndex { return text.endIndex }
            return text.indices.first { $0 == index }
        }
        guard let editorSelection, let lower = boundary(editorSelection.lowerBound),
              let upper = boundary(editorSelection.upperBound), lower <= upper
        else {
            self.init(text: text)
            return
        }
        self.init(text: text, selection: NSRange(lower ..< upper, in: text))
    }

    func applying(_ transcript: String, to current: String) -> (text: String, caret: NSRange)? {
        // Canonically equivalent drafts can have different UTF-16 offsets.
        guard draft.utf8.elementsEqual(current.utf8) else { return nil }
        let phrase = transcript.trimmingCharacters(in: .whitespacesAndNewlines)
        let count = draft.utf16.count
        guard !phrase.isEmpty, (0 ... count).contains(selection.location),
              (0 ... count - selection.location).contains(selection.length),
              let range = Range(selection, in: draft),
              range.lowerBound == draft.endIndex || draft.indices.contains(range.lowerBound),
              range.upperBound == draft.endIndex || draft.indices.contains(range.upperBound) else { return nil }

        let before = draft[..<range.lowerBound]
        let after = draft[range.upperBound...]
        var result = String(before)
        if needsSpace(before.last, phrase.first) { result += " " }
        result += phrase
        if needsSpace(phrase.last, after.first) { result += " " }
        let caret = NSRange(location: result.utf16.count, length: 0)
        result.append(contentsOf: after)
        guard Range(caret, in: result) != nil else { return nil }
        return (result, caret)
    }

    private func needsSpace(_ left: Character?, _ right: Character?) -> Bool {
        guard let left, let right, !left.isWhitespace, !right.isWhitespace else { return false }
        return !"([{“‘«/-".contains(left) && !".,;:!?…)]}”’»%/-".contains(right)
    }
}
