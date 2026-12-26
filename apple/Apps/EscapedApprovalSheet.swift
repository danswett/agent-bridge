import AgentBridgeAppleCore
import SwiftUI

/// Approve for an approval the host escaped anything in (#832, ui.md §6.4 "Escaped approvals"): the
/// escaped command in full, what its boxed codes stand for, and Approve only at the command's end.
/// Nothing is signed until that button is pressed.
struct EscapedApprovalSheet: View {
    let question: BridgeQuestion
    let title: String
    let machine: String
    let approve: () -> Void
    @Environment(\.dismiss) private var dismiss
    @State private var ready = false
    @State private var endShown = false

    var body: some View {
        NavigationStack {
            ScrollView {
                LazyVStack(alignment: .leading, spacing: 12) {
                    Text("\(title) on \(machine)").foregroundStyle(.secondary)
                    ForEach(question.escapedWarnings, id: \.self) { Text($0) }
                    ApprovalMessage(question.message).font(.body.monospaced())
                    Button("I've read it. Approve once") {
                        approve()
                        dismiss()
                    }
                    .accessibilityLabel("Approve once: I've read the escaped command")
                    .buttonStyle(.borderedProminent)
                    .disabled(!ready)
                    // The second counts only while the button, at the command's end, is on screen: a lazy stack can
                    // build it early, and scrolling it away restarts the wait.
                    .onScrollVisibilityChange(threshold: 1) { endShown = $0 }
                    .task(id: endShown) {
                        guard endShown, !ready else { return }
                        // A cancelled wait (scrolled away or closed) leaves the button off.
                        do { try await Task.sleep(for: .seconds(1)) } catch { return }
                        ready = true
                        AccessibilityNotification.Announcement("Approve is now available").post()
                    }
                }
                .padding()
            }
            .safeAreaInset(edge: .bottom) {
                if !ready {
                    Text("Scroll to the end to approve.").font(.footnote).foregroundStyle(.secondary).padding(8)
                }
            }
            .navigationTitle("Approve a command with hidden characters?")
            .toolbar { ToolbarItem(placement: .cancellationAction) { Button("Cancel") { dismiss() } } }
        }
        #if os(macOS)
        .frame(minWidth: 480, idealWidth: 600, minHeight: 420, idealHeight: 600)
        #endif
    }
}
