import AgentBridgeAppleCore
import SwiftUI

struct ConversationPrompt: View {
    let message: String

    var body: some View {
        Text(verbatim: message)
        #if os(macOS)
            .font(.system(size: 15))
        #endif
            .lineSpacing(4)
            .textSelection(.enabled)
            .accessibilityElement(children: .ignore)
            .accessibilityLabel("You, \(message)")
            .padding(.horizontal, 16)
            .padding(.vertical, 11)
            .background(.primary.opacity(0.065), in: .rect(cornerRadius: 20))
            .frame(maxWidth: 590, alignment: .trailing)
            .padding(.leading, 32)
            .frame(maxWidth: .infinity, alignment: .trailing)
    }
}
