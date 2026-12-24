import SwiftUI
#if os(iOS)
    import UIKit
#endif

@main
struct AgentBridgeApp: App {
    @State private var store = BridgeStore()
    #if os(iOS)
        @UIApplicationDelegateAdaptor(PushAppDelegate.self) private var pushDelegate
    #endif
    @Environment(\.scenePhase) private var scenePhase

    var body: some Scene {
        WindowGroup(id: "workbench") {
            SessionWorkbench(store: store)
            #if os(iOS)
                .onAppear {
                    guard store.notifications.push == nil else { return }
                    store.notifications.push = pushDelegate.push
                    Task { await store.notifications.refreshAuthorization() }
                }
            #endif
            #if os(macOS)
                .frame(minWidth: 720, minHeight: 480)
            #endif
        }
        #if os(macOS)
        .defaultSize(width: 1080, height: 760)
        #endif
        .onChange(of: scenePhase) { _, phase in
            store.notifications.setForeground(phase == .active)
            #if os(iOS)
                store.mobilePhaseChanged(phase)
                if phase == .active { Task { await store.notifications.refreshAuthorization() } }
            #endif
        }
        #if os(macOS)
            MenuBarExtra {
                BridgeMenuView(store: store)
            } label: {
                let waiting = store.entries.lazy.filter { $0.session.question != nil }.count
                Label(waiting == 0 ? "Agent Bridge" : "\(waiting)", systemImage: "terminal")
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
            ForEach(Array(store.entries.filter { $0.session.question != nil }.prefix(8))) { entry in
                Button("\(entry.machineName): \(entry.session.title)") {
                    store.selectedSessionID = entry.id
                    openWindow(id: "workbench")
                    NSApp.activate(ignoringOtherApps: true)
                }
            }
            Button("Open Agent Bridge") { openWindow(id: "workbench"); NSApp.activate(ignoringOtherApps: true) }
            Button("Reconnect", action: store.connect).disabled(store.isSample || store.isFixture)
            Divider()
            Button("Quit Agent Bridge") { NSApp.terminate(nil) }
        }
    }
#endif

#if os(iOS)
    /// Forwards APNs token callbacks to the push registration model (#2443 A6b).
    /// The token stays in memory; nothing sends it anywhere yet.
    final class PushAppDelegate: NSObject, UIApplicationDelegate {
        @MainActor lazy var push = NativePushRegistration(
            register: { UIApplication.shared.registerForRemoteNotifications() },
            unregister: { UIApplication.shared.unregisterForRemoteNotifications() }
        )

        func application(_: UIApplication, didRegisterForRemoteNotificationsWithDeviceToken deviceToken: Data) {
            MainActor.assumeIsolated { push.didRegister(deviceToken: deviceToken) }
        }

        func application(_: UIApplication, didFailToRegisterForRemoteNotificationsWithError _: Error) {
            MainActor.assumeIsolated { push.didFailToRegister() }
        }
    }
#endif
