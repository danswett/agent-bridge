import AgentBridgeAppleCore
import SwiftUI

struct RenameDraft: Identifiable {
    let id = UUID()
    let title: String
    let hasCustomTitle: Bool
    let machine: String
    let save: @MainActor (String) async throws -> Void
}

struct RenameSessionView: View {
    let draft: RenameDraft
    @Environment(\.dismiss) private var dismiss
    @FocusState private var focused: Bool
    @State private var name: String
    @State private var selection: TextSelection?
    @State private var saving = false
    @State private var problem: String?

    init(draft: RenameDraft) {
        self.draft = draft
        _name = State(initialValue: draft.title)
    }

    private var normalized: String? { try? SessionTitle.normalized(name) }

    private var canSave: Bool {
        guard let normalized else { return false }
        return normalized != draft.title.trimmingCharacters(in: .whitespacesAndNewlines)
            && (!normalized.isEmpty || draft.hasCustomTitle)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            Text("Rename Session").font(.title2.weight(.semibold))
            VStack(alignment: .leading, spacing: 8) {
                TextField("Session name", text: $name, selection: $selection)
                    .accessibilityIdentifier("session.name")
                    .textFieldStyle(.roundedBorder)
                    .controlSize(.large)
                    .focused($focused)
                    .onSubmit { if canSave { submit(name) } }
                    .onChange(of: name) { problem = nil }
                    .disabled(saving)
                if let problem {
                    Text(problem).foregroundStyle(.red).fixedSize(horizontal: false, vertical: true)
                } else if normalized == nil {
                    Text("Use up to 120 characters without controls or invisible characters.")
                        .foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                } else {
                    Label(draft.machine, systemImage: "desktopcomputer")
                        .font(.callout).foregroundStyle(.secondary).lineLimit(1)
                }
            }
            if draft.hasCustomTitle {
                Button("Reset to Original") { submit("") }
                    .accessibilityIdentifier("session.rename.reset")
                    .buttonStyle(.borderless).disabled(saving)
            }
            HStack {
                if saving { ProgressView().controlSize(.small) }
                Spacer()
                Button("Cancel", role: .cancel) { dismiss() }
                    .accessibilityIdentifier("session.rename.cancel")
                    .buttonStyle(.glass)
                    .keyboardShortcut(.cancelAction)
                Button("Save") { submit(name) }
                    .accessibilityIdentifier("session.rename.save")
                    .buttonStyle(.glassProminent)
                    .keyboardShortcut(.defaultAction)
                    .disabled(!canSave)
            }
            .disabled(saving)
        }
        .padding(24)
        #if os(macOS)
            .frame(width: 420)
        #else
            .presentationDetents([.medium, .large])
        #endif
            .interactiveDismissDisabled(saving)
            .onAppear {
                focused = true
                selection = TextSelection(range: name.startIndex ..< name.endIndex)
            }
    }

    private func submit(_ input: String) {
        guard !saving else { return }
        saving = true
        problem = nil
        Task {
            do {
                try await draft.save(input)
                dismiss()
            } catch {
                saving = false
                problem = BridgeShownError.sentence(for: error)
                focused = true
            }
        }
    }
}
