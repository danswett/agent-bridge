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
        let scalars = message.unicodeScalars
        for index in scalars.indices {
            let scalar = scalars[index]
            let value = scalar.value
            let properties = scalar.properties
            let mark: Bool = switch properties.generalCategory {
            case .nonspacingMark, .spacingMark, .enclosingMark: true
            default: false
            }
            let rtl: Bool = switch value {
            case 0x590 ... 0x8FF, 0xFB1D ... 0xFDFF, 0xFE70 ... 0xFEFF, 0x10800 ... 0x10FFF, 0x1E800 ... 0x1EFFF: true
            default: false
            }
            let hidden = Self.hidden(scalar) || (blankBase && mark)
            if !mark {
                blankBase = properties.isWhitespace
            }
            if hidden {
                hasHidden = true
            }
            if rtl {
                hasRightToLeft = true
            }
            if (0x2013 ... 0x2015).contains(value) || (0x2018 ... 0x201E).contains(value) {
                hasPowerShellLookAlikes = true
            }
            // A CR in CRLF still warrants the warning. Only a bare CR needs an escape.
            if scalar == "\r" {
                let next = scalars.index(after: index)
                if next != scalars.endIndex, scalars[next] == "\n" {
                    continue
                }
            }
            if hidden || rtl {
                rendered += String(format: value > 0xFFFF ? "\\u{%X}" : "\\u%04X", value)
            } else {
                rendered.unicodeScalars.append(scalar)
            }
        }
        text = rendered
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
