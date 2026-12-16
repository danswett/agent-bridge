#if os(iOS)
    import ActivityKit
    import SwiftUI
    import WidgetKit

    /// Counts come from synchronized hosts only. A background suspension is a pause,
    /// so the last reading expires on its own instead of reporting zero sessions.
    struct SessionFeed: Equatable {
        let counts: SessionCounts?
        enum Scope: Equatable {
            case signedOut, demo, account(String, String)
        }

        let scope: Scope

        @MainActor init(_ store: BridgeStore) {
            let live = store.canonicalHosts.filter(\.isLive)
            #if DEBUG && targetEnvironment(simulator)
                if store.isFixture {
                    scope = .demo
                    counts = live.isEmpty ? nil : SessionCounts(live.flatMap(\.sessions))
                    return
                }
            #endif
            guard store.followingRelay, !store.isSample, let origin = store.activeOrigin, let account = store.activeAccountID else {
                scope = .signedOut
                counts = nil
                return
            }
            scope = .account(origin, account)
            let expected = Set(store.roster.filter(\.online).map(\.id))
            counts = SessionCounts.synchronized(expected: expected, live: Set(live.map(\.id)), sessions: live.flatMap(\.sessions))
        }

        var snapshot: BridgeSnapshot? {
            var value = counts?.snapshot(at: .now)
            if scope == .demo { value?.demo = true }
            return value
        }
    }

    @MainActor @Observable
    final class SessionGlances {
        typealias Summary = Activity<BridgeActivityAttributes>
        private(set) var following = false
        private var scope: SessionFeed.Scope?
        private var ending: Task<Void, Never>?
        private var warnedAboutStorage = false
        var problem: String?

        func toggle(_ feed: SessionFeed) async {
            guard ending == nil, scope == feed.scope else { return }
            if !Summary.activities.isEmpty {
                await end()
                return
            }
            guard let snapshot = feed.snapshot, snapshot.total > 0 else { return }
            guard ActivityAuthorizationInfo().areActivitiesEnabled else {
                problem = "Allow Live Activities for Slipgates in Settings to follow sessions."
                return
            }
            do {
                let activity = try Summary.request(attributes: BridgeActivityAttributes(),
                                                   content: content(snapshot), pushType: nil)
                observe(activity)
            } catch {
                problem = "Couldn’t start a Live Activity. Check Live Activities in Settings."
            }
        }

        func refresh(_ feed: SessionFeed) async {
            // Finish revoking the previous activity before another task can publish.
            await ending?.value
            guard !Task.isCancelled else { return }
            // A cold launch has no proof that an old activity belongs to this account.
            // Never carry an opt-in across a sign-out, account or relay change.
            if scope != feed.scope {
                scope = feed.scope
                write(nil)
                await end()
            }
            guard !Task.isCancelled, scope == feed.scope else { return }
            if let activity = Summary.activities.first, !following { observe(activity) }
            // Reload only when counts change or the previous reading is close to expiring.
            while let snapshot = feed.snapshot, scope == feed.scope, !Task.isCancelled {
                write(snapshot)
                if snapshot.total == 0 {
                    await end()
                } else {
                    for activity in Summary.activities {
                        await activity.update(content(snapshot))
                    }
                }
                do { try await Task.sleep(for: .seconds(240)) } catch { return }
            }
        }

        private func observe(_ activity: Summary) {
            following = true
            Task {
                for await state in activity.activityStateUpdates where state == .ended || state == .dismissed {
                    following = Summary.activities.contains { $0.id != activity.id }
                    break
                }
            }
        }

        private func write(_ snapshot: BridgeSnapshot?) {
            do {
                try BridgeSnapshot.save(snapshot)
                WidgetCenter.shared.reloadTimelines(ofKind: "BridgeSessions")
            } catch {
                guard snapshot != nil, !warnedAboutStorage else { return }
                warnedAboutStorage = true
                problem = "Widgets can’t access the shared container. Check the App Group for both targets."
            }
        }

        private func end() async {
            if let ending { return await ending.value }
            let task = Task {
                for activity in Summary.activities {
                    await activity.end(nil, dismissalPolicy: .immediate)
                }
                following = false
                ending = nil
            }
            ending = task
            await task.value
        }

        private func content(_ snapshot: BridgeSnapshot) -> ActivityContent<BridgeSnapshot> {
            ActivityContent(state: snapshot, staleDate: snapshot.staleDate)
        }
    }
#endif
