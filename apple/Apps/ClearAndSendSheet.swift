import AgentBridgeAppleCore
import SwiftUI

/// Clear and send (#804, v1-sessions.md "Clear and send"): what the input box holds and will be deleted, then
/// what will be sent in its place. Nothing is signed until the button at the end is pressed; Cancel keeps the box.
struct ClearAndSendSheet: View {
    let box: BridgeReplyBox
    let reply: String
    let title: String
    let machine: String
    let confirm: () -> Void
    @Environment(\.dismiss) private var dismiss
    @State private var ready = false

    var body: some View {
        NavigationStack {
            ScrollView {
                LazyVStack(alignment: .leading, spacing: 12) {
                    Text("\(title) on \(machine)").foregroundStyle(.secondary)
                    Text("This deletes what the input box holds:").font(.headline)
                    ApprovalMessage(box.text, marks: box.marks).font(.body.monospaced())
                    Text("Then it sends:").font(.headline)
                    Text(reply).textSelection(.enabled)
                    Button("Delete It and Send", role: .destructive) {
                        confirm()
                        dismiss()
                    }
                    .buttonStyle(.borderedProminent)
                    .disabled(!ready)
                    .task {
                        do {
                            try await Task.sleep(for: .seconds(1))
                        } catch {
                            return
                        }
                        ready = true
                    }
                }
                .padding()
            }
            .navigationTitle("Clear the input box?")
            .toolbar { ToolbarItem(placement: .cancellationAction) { Button("Cancel") { dismiss() }.keyboardShortcut(.defaultAction) } }
        }
        #if os(macOS)
        .frame(minWidth: 480, idealWidth: 600, minHeight: 420, idealHeight: 600)
        #endif
    }
}
