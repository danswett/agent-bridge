import AgentBridgeAppleCore
import SwiftUI

struct ApprovalMessage: View {
    private let presentation: ApprovalPresentation

    init(_ message: String) {
        presentation = ApprovalPresentation(message)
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
            Text(verbatim: presentation.text)
                .font(.body.monospaced())
                .lineLimit(nil)
                .fixedSize(horizontal: false, vertical: true)
                .frame(maxWidth: .infinity, alignment: .leading)
                .environment(\.layoutDirection, .leftToRight)
                .textSelection(.enabled)
        }
    }
}
