import AgentBridgeAppleCore
import SwiftUI

struct ApprovalMessage: View {
    private let presentation: ApprovalPresentation
    private let marked: AttributedString?

    /// `marks` are the host's UTF-16 ranges of the escapes it wrote; each is boxed when the text is shown as sent.
    init(_ message: String, marks: [BridgeEscaped.Mark] = []) {
        presentation = ApprovalPresentation(message)
        marked = marks.isEmpty || presentation.text != message ? nil : Self.boxed(message, marks: marks)
    }

    private static func boxed(_ message: String, marks: [BridgeEscaped.Mark]) -> AttributedString? {
        var text = AttributedString(message)
        for mark in marks {
            let start = String.Index(utf16Offset: mark.start, in: message)
            let end = String.Index(utf16Offset: mark.start + mark.length, in: message)
            guard let lower = AttributedString.Index(start, within: text),
                  let upper = AttributedString.Index(end, within: text), lower <= upper else { return nil }
            text[lower ..< upper].backgroundColor = Color.yellow.opacity(0.35)
            text[lower ..< upper].underlineStyle = Text.LineStyle.single
        }
        return text
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            if presentation.hasHidden {
                Text("Contains hidden characters")
            }
            if presentation.hasRightToLeft {
                Text("Contains right-to-left text")
            }
            if presentation.hasPowerShellLookAlikes {
                Text("Contains PowerShell look-alikes")
            }
            if marked != nil {
                Text("Marked characters are boxed")
            }
            Group {
                if let marked {
                    Text(marked)
                } else {
                    Text(verbatim: presentation.text)
                }
            }
                .font(.body.monospaced())
                .lineLimit(nil)
                .fixedSize(horizontal: false, vertical: true)
                .frame(maxWidth: .infinity, alignment: .leading)
                .environment(\.layoutDirection, .leftToRight)
                .textSelection(.enabled)
        }
    }
}
