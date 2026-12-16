import SwiftUI

@main
struct AgentBridgeApp: App {
    @State private var store = BridgeStore()
    @Environment(\.scenePhase) private var scenePhase

    var body: some Scene {
        WindowGroup(id: "workbench") {
            SessionWorkbench(store: store)
            #if os(macOS)
                .frame(minWidth: 720, minHeight: 480)
            #endif
        }
        #if os(macOS)
        .defaultSize(width: 1080, height: 760)
        #endif
        .commands { WaitingSessionCommands() }
        .onChange(of: scenePhase) { _, phase in
            store.notifications.setForeground(phase == .active)
            #if os(iOS)
                if phase == .background {
                    store.suspend()
                }
                if phase == .active, store.hasStarted {
                    store.resume()
                }
            #endif
        }
        #if os(macOS)
            MenuBarExtra {
                BridgeMenuView(store: store)
            } label: {
                let count = SessionAttentionList(store.entries, samples: store.isSample).waiting.count
                HStack(spacing: 3) {
                    Image("MenuBarIcon").renderingMode(.template)
                    if count > 0 { Text("\(count)").monospacedDigit() }
                }
                .accessibilityElement(children: .ignore)
                .accessibilityLabel("\(Brand.shortName). Needs you · \(count)")
            }
        #endif
    }
}

#if os(macOS)
    private struct BridgeMenuView: View {
        @Bindable var store: BridgeStore
        @Environment(\.openWindow) private var openWindow
        var body: some View {
            Text(store.connectionStatus)
            Divider()
            ForEach(SessionAttentionList(store.entries, samples: store.isSample).menuEntries) { entry in
                Button("\(entry.machineName): \(entry.session.title)") {
                    store.selectedSessionID = entry.id
                    openWindow(id: "workbench")
                    NSApp.activate(ignoringOtherApps: true)
                }
            }
            Button("Open \(Brand.shortName)") { openWindow(id: "workbench"); NSApp.activate(ignoringOtherApps: true) }
            Button("Reconnect", action: store.connect).disabled(store.isSample || store.isFixture)
            Divider()
            Button("Quit \(Brand.shortName)") { NSApp.terminate(nil) }
        }
    }
#endif

private struct WaitingSessionKey: FocusedValueKey {
    typealias Value = @MainActor () -> Void
}

extension FocusedValues {
    var nextWaitingSession: (@MainActor () -> Void)? {
        get { self[WaitingSessionKey.self] }
        set { self[WaitingSessionKey.self] = newValue }
    }
}

private struct WaitingSessionCommands: Commands {
    @FocusedValue(\.nextWaitingSession) private var next

    var body: some Commands {
        CommandMenu("Sessions") {
            Button("Next Waiting Session") { next?() }
                .keyboardShortcut("j", modifiers: [.command, .shift])
                .disabled(next == nil)
        }
    }
}
