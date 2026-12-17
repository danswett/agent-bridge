import Foundation

/// Display only. The answer still refers to the original question, never this text.
public struct ApprovalPresentation: Sendable {
    public let text: String
    public private(set) var hasHidden = false
    public private(set) var hasRightToLeft = false
    public private(set) var hasPowerShellLookAlikes = false

    public init(_ message: String) {
        var rendered = ""
        rendered.reserveCapacity(message.utf8.count)
        var blankBase = true
        var displayBlankBase = true
        let scalars = message.unicodeScalars
        var index = scalars.startIndex
        while index < scalars.endIndex {
            let start = index
            let original = scalars[index]
            scalars.formIndex(after: &index)
            // The host may already have escaped a character. Inspect its value
            // for the notes, but never reconstruct that character on the card.
            let escape = original == "\\" ? Self.escapedValue(in: scalars, from: &index) : nil
            // An escape ends on a visible digit or brace even if it represents whitespace.
            if escape != nil { displayBlankBase = false }
            let value = escape ?? original.value
            guard let scalar = Unicode.Scalar(value) else {
                // An isolated UTF-16 surrogate is hidden and cannot form a Swift scalar.
                hasHidden = true
                blankBase = false
                rendered.unicodeScalars.append(contentsOf: scalars[start ..< index])
                continue
            }
            let properties = scalar.properties
            let mark = switch properties.generalCategory {
            case .nonspacingMark, .spacingMark, .enclosingMark: true
            default: false
            }
            let rtl = switch value {
            case 0x590 ... 0x8FF, 0xFB1D ... 0xFDFF, 0xFE70 ... 0xFEFF, 0x10800 ... 0x10FFF, 0x1E800 ... 0x1EFFF: true
            default: false
            }
            let alwaysHidden = Self.hidden(scalar)
            let hidden = alwaysHidden || (blankBase && mark)
            if hidden { hasHidden = true }
            if rtl { hasRightToLeft = true }
            if escape != nil {
                // Printable escapes stay ordinary text. A run of hidden marks
                // keeps its base rather than attaching to the last hex digit.
                if !hidden, !rtl {
                    blankBase = false
                } else if !mark {
                    blankBase = properties.isWhitespace
                }
                rendered.unicodeScalars.append(contentsOf: scalars[start ..< index])
                continue
            }
            let reveal = alwaysHidden || rtl || (displayBlankBase && mark)
            if !mark {
                blankBase = properties.isWhitespace
                displayBlankBase = blankBase
            }
            if (0x2013 ... 0x2015).contains(value) || (0x2018 ... 0x201E).contains(value) {
                hasPowerShellLookAlikes = true
            }
            // A CR in CRLF still warrants the warning. Only a bare CR needs an escape.
            if scalar == "\r", index != scalars.endIndex, scalars[index] == "\n" {
                continue
            }
            if reveal {
                rendered += String(format: value > 0xFFFF ? "\\u{%X}" : "\\u%04X", value)
            } else {
                rendered.unicodeScalars.append(scalar)
            }
        }
        text = message.isEmpty ? "No approval message was provided." : rendered
    }

    /// Bounded lookahead for \uXXXX, \u{X...} and adjacent UTF-16 surrogate escapes.
    /// A malformed escape leaves the cursor immediately after the original slash.
    private static func escapedValue(in source: String.UnicodeScalarView, from index: inout String.Index) -> UInt32? {
        var cursor = index
        func take(_ scalar: Unicode.Scalar) -> Bool {
            guard cursor != source.endIndex, source[cursor] == scalar else { return false }
            source.formIndex(after: &cursor)
            return true
        }
        func hex(_ limit: Int) -> UInt32? {
            var value: UInt32 = 0
            for offset in 0 ..< limit {
                guard cursor != source.endIndex else { return nil }
                let digit = source[cursor]
                if limit == 6, offset > 0, digit == "}" { break }
                guard digit.isASCII, let n = Character(digit).hexDigitValue else { return nil }
                value = value * 16 + UInt32(n)
                source.formIndex(after: &cursor)
            }
            return value
        }

        guard take("u") else { return nil }
        if take("{") {
            guard let value = hex(6), take("}"), value <= 0x10FFFF else { return nil }
            index = cursor
            return value
        }
        guard let first = hex(4) else { return nil }
        index = cursor
        if (0xD800 ... 0xDBFF).contains(first), take("\\"), take("u"),
           let low = hex(4), (0xDC00 ... 0xDFFF).contains(low)
        {
            index = cursor
            return 0x10000 + (first - 0xD800) * 1024 + (low - 0xDC00)
        }
        return first
    }

    private static func hidden(_ scalar: Unicode.Scalar) -> Bool {
        if scalar.properties.isDefaultIgnorableCodePoint || scalar.value == 0x2800 {
            return true
        }
        switch scalar.properties.generalCategory {
        case .format, .privateUse, .unassigned, .surrogate, .lineSeparator, .paragraphSeparator: return true
        case .control: return scalar != "\n" && scalar != "\t"
        case .spaceSeparator: return scalar != " "
        default: return false
        }
    }
}
