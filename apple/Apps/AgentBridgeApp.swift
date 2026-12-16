import SwiftUI

@main
struct AgentBridgeApp: App {
    @State private var store = BridgeStore()
    @AppStorage(AppAppearance.preference) private var appearance = AppAppearance.system.rawValue
    @Environment(\.scenePhase) private var scenePhase

    #if os(iOS)
        @State private var glances = SessionGlances()
    #endif

    #if os(macOS)
        private var workbenchSize: CGSize {
            #if DEBUG
                if CommandLine.arguments.contains("--ui-fixture"), CommandLine.arguments.contains("--compact-workbench") {
                    return CGSize(width: 720, height: 480)
                }
            #endif
            return CGSize(width: 1106, height: 860)
        }
    #endif

    var body: some Scene {
        #if os(macOS)
            // The store has one selection. Opening another workbench must never
            // replace a draft in the first window with another chat's controls.
            Window("Slipgates", id: "workbench") {
                SessionWorkbench(store: store).frame(minWidth: 720, minHeight: 480)
                    .preferredColorScheme(AppAppearance.saved(appearance).scheme)
            }
            .windowToolbarStyle(.unified)
            .defaultSize(workbenchSize)
            .onChange(of: scenePhase) { _, phase in
                store.notifications.setForeground(phase == .active)
            }
        #else
            WindowGroup(id: "workbench") {
                SessionWorkbench(store: store).environment(glances)
                    .preferredColorScheme(AppAppearance.saved(appearance).scheme)
            }
            .onChange(of: scenePhase) { _, phase in
                store.notifications.setForeground(phase == .active)
                if phase == .background {
                    store.suspend()
                }
                if phase == .active, store.hasStarted {
                    store.resume()
                }
            }
        #endif
        #if os(macOS)
            WindowGroup("Local Agent", id: "local-agent") {
                MacAgentView(store: store)
                    .preferredColorScheme(AppAppearance.saved(appearance).scheme)
            }
            .defaultSize(width: 740, height: 640)
            .commands {
                CommandGroup(after: .newItem) { NewLocalAgentButton().keyboardShortcut("n", modifiers: [.command, .shift]) }
            }

            Settings {
                DesktopSettings(store: store)
                    .preferredColorScheme(AppAppearance.saved(appearance).scheme)
            }

            MenuBarExtra {
                BridgeMenuView(store: store)
            } label: {
                let waiting = store.entries.filter(\.needsYou).count
                HStack(spacing: 4) {
                    Image("MenuBarIcon").accessibilityLabel("Slipgates")
                    if waiting > 0 {
                        Text("\(waiting)").accessibilityLabel("\(waiting) sessions need you")
                    }
                }
            }
        #endif
    }
}

#if os(macOS)
    struct NewLocalAgentButton: View {
        @Environment(\.openWindow) private var openWindow
        var body: some View {
            Button("New Local Agent", systemImage: "terminal") {
                openWindow(id: "local-agent")
                NSApp.activate()
            }
        }
    }

    private struct BridgeMenuView: View {
        @Bindable var store: BridgeStore
        @Environment(\.openWindow) private var openWindow
        var body: some View {
            Text(store.connectionStatus)
            Divider()
            ForEach(store.entries.filter(\.needsYou).sorted {
                ($0.session.question?["askedAt"]?.string ?? $0.session.updatedAt ?? "") < ($1.session.question?["askedAt"]?.string ?? $1.session.updatedAt ?? "")
            }.prefix(8)) { entry in
                Button("\(entry.machineName): \(entry.session.title)") {
                    store.selectedSessionID = entry.id
                    openWindow(id: "workbench")
                    NSApp.activate(ignoringOtherApps: true)
                }
            }
            NewLocalAgentButton()
            Button("Open Slipgates") { openWindow(id: "workbench"); NSApp.activate(ignoringOtherApps: true) }
            Button("Reconnect", action: store.connect).disabled(store.isSample || store.isFixture)
            Divider()
            SettingsLink { Label("Settings…", systemImage: "gearshape") }
            Button("Quit Slipgates") { NSApp.terminate(nil) }
        }
    }
#endif
