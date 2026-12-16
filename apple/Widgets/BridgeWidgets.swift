import ActivityKit
import Foundation
import SwiftUI
import WidgetKit

@main
struct BridgeWidgets: WidgetBundle {
    var body: some Widget {
        SessionsWidget()
        SessionsActivity()
    }
}

private struct SnapshotEntry: TimelineEntry {
    let date: Date
    let snapshot: BridgeSnapshot?

    init(date: Date = .now, snapshot: BridgeSnapshot?) {
        self.date = date
        self.snapshot = snapshot
    }

    init(_ context: ActivityViewContext<BridgeActivityAttributes>) {
        self.init(date: context.isStale ? context.state.staleDate : .now, snapshot: context.state)
    }

    var current: BridgeSnapshot? {
        guard let snapshot, max(date, .now) < snapshot.staleDate else { return nil }
        return snapshot
    }

    var needsYou: Bool { (current?.waiting ?? 0) > 0 }
    var url: URL? { URL(string: needsYou ? "agentbridge://sessions/waiting" : "agentbridge://sessions") }
    var tint: Color { needsYou ? .orange : .teal }
    var symbol: String {
        if current == nil { return snapshot == nil ? "terminal" : "clock" }
        return needsYou ? "questionmark.bubble.fill" : "terminal.fill"
    }

    var headline: String {
        guard let current else { return snapshot == nil ? "Open Slipgates" : "Open to refresh" }
        if needsYou { return "\(current.waiting) waiting" }
        if current.working > 0 { return "\(current.working) working" }
        return current.total == 0 ? "No sessions" : "All idle"
    }
}

private struct SessionProvider: TimelineProvider {
    func placeholder(in _: Context) -> SnapshotEntry {
        SnapshotEntry(snapshot: BridgeSnapshot(total: 6, waiting: 2, working: 3, updatedAt: .now))
    }

    func getSnapshot(in context: Context, completion: @escaping @Sendable (SnapshotEntry) -> Void) {
        completion(context.isPreview ? placeholder(in: context) : SnapshotEntry(snapshot: BridgeSnapshot.read()))
    }

    func getTimeline(in _: Context, completion: @escaping @Sendable (Timeline<SnapshotEntry>) -> Void) {
        let entry = SnapshotEntry(snapshot: BridgeSnapshot.read())
        guard let current = entry.current else {
            completion(Timeline(entries: [entry], policy: .never))
            return
        }
        // WidgetKit can delay the next refresh. Schedule expiry in this timeline too.
        let expired = SnapshotEntry(date: current.staleDate, snapshot: current)
        completion(Timeline(entries: [entry, expired], policy: .after(current.staleDate)))
    }
}

private struct SessionsWidget: Widget {
    var body: some WidgetConfiguration {
        StaticConfiguration(kind: "BridgeSessions", provider: SessionProvider()) { entry in
            SessionWidgetView(entry: entry)
                .containerBackground(.fill.tertiary, for: .widget)
                .widgetURL(entry.url)
                .privacySensitive()
        }
        .configurationDisplayName("Slipgates")
        .description("See how many sessions are working or waiting for you.")
        .supportedFamilies([.systemSmall, .systemMedium, .accessoryCircular, .accessoryRectangular, .accessoryInline])
    }
}

private struct SessionWidgetView: View {
    @Environment(\.widgetFamily) private var family
    let entry: SnapshotEntry

    var body: some View {
        switch family {
        case .accessoryInline:
            Label(entry.headline, systemImage: entry.symbol)
        case .accessoryCircular:
            ZStack {
                AccessoryWidgetBackground()
                VStack(spacing: 0) {
                    Image(systemName: entry.symbol).font(.caption)
                    CompactCount(entry: entry)
                }
            }.accessibilityElement(children: .combine)
        case .accessoryRectangular:
            VStack(alignment: .leading) {
                Label(entry.snapshot?.demo == true ? "Demo sessions" : "Slipgates", systemImage: entry.symbol).font(.headline).widgetAccentable()
                Text(entry.headline)
                if let current = entry.current, entry.needsYou { Text("\(current.working) working") }
            }.lineLimit(1).minimumScaleFactor(0.75)
        default:
            SessionSummary(entry: entry, compact: family == .systemSmall)
        }
    }
}

private struct SessionSummary: View {
    let entry: SnapshotEntry
    var compact = false

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            Label(entry.snapshot?.demo == true ? "Demo sessions" : "Slipgates", systemImage: entry.symbol)
                .font(.subheadline.bold()).foregroundStyle(entry.tint).widgetAccentable()
            if let current = entry.current, current.total > 0 {
                if compact {
                    Text(entry.headline).font(.title2.bold())
                    Text(entry.needsYou ? "\(current.working) working" : "\(current.total) total").font(.callout)
                } else {
                    HStack {
                        metric(current.total, "Sessions")
                        metric(current.working, "Working")
                        metric(current.waiting, "Waiting").widgetAccentable(entry.needsYou)
                    }
                }
            } else {
                Text(entry.headline).font(.headline)
            }
            if let snapshot = entry.snapshot {
                HStack(spacing: 4) {
                    Text(entry.current == nil ? "Last seen" : "Updated")
                    Text(snapshot.updatedAt, style: .time)
                }.font(.caption).foregroundStyle(.secondary)
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .lineLimit(1).minimumScaleFactor(0.7)
        .monospacedDigit().privacySensitive()
    }

    private func metric(_ count: Int, _ title: LocalizedStringKey) -> some View {
        VStack(alignment: .leading, spacing: 2) {
            Text(count, format: .number).font(.title.bold())
            Text(title).font(.caption)
        }
        .accessibilityElement(children: .combine)
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}

private struct CompactCount: View {
    let entry: SnapshotEntry

    var body: some View {
        if let current = entry.current {
            let count = entry.needsYou ? current.waiting : current.total
            Text(count > 99 ? "99+" : "\(count)").monospacedDigit()
                .accessibilityLabel(entry.needsYou ? "\(count) waiting" : "\(count) sessions")
                .privacySensitive()
        } else {
            Text("–").accessibilityLabel(entry.headline)
        }
    }
}

private struct SessionsActivity: Widget {
    var body: some WidgetConfiguration {
        ActivityConfiguration(for: BridgeActivityAttributes.self) { context in
            let entry = SnapshotEntry(context)
            SessionSummary(entry: entry).padding().widgetURL(entry.url)
        } dynamicIsland: { context in
            let entry = SnapshotEntry(context)
            let icon = Image(systemName: entry.symbol).foregroundStyle(entry.tint)
                .accessibilityLabel(entry.headline).privacySensitive()
            return DynamicIsland {
                DynamicIslandExpandedRegion(.bottom) {
                    SessionSummary(entry: entry).padding(.horizontal, 8)
                }
            } compactLeading: {
                icon
            } compactTrailing: {
                CompactCount(entry: entry)
            } minimal: {
                icon
            }
            .widgetURL(entry.url)
            .keylineTint(entry.tint)
        }
    }
}

#if DEBUG
    #Preview("Home Screen", as: .systemSmall) {
        SessionsWidget()
    } timeline: {
        SnapshotEntry(snapshot: BridgeSnapshot(total: 6, waiting: 2, working: 3, updatedAt: .now))
        SnapshotEntry(snapshot: BridgeSnapshot(total: 1, waiting: 0, working: 0, updatedAt: .now))
        SnapshotEntry(snapshot: nil)
    }

    #Preview("Work in progress", as: .systemMedium) {
        SessionsWidget()
    } timeline: {
        SnapshotEntry(snapshot: BridgeSnapshot(total: 6, waiting: 0, working: 3, updatedAt: .now))
        SnapshotEntry(snapshot: BridgeSnapshot(total: 6, waiting: 0, working: 3, updatedAt: .now.addingTimeInterval(-360)))
    }

    #Preview("Lock Screen", as: .accessoryRectangular) {
        SessionsWidget()
    } timeline: {
        SnapshotEntry(snapshot: BridgeSnapshot(total: 6, waiting: 1, working: 3, updatedAt: .now))
    }

    #Preview("Sessions", as: .content, using: BridgeActivityAttributes()) {
        SessionsActivity()
    } contentStates: {
        BridgeSnapshot(total: 3, waiting: 0, working: 2, updatedAt: .now)
        BridgeSnapshot(total: 3, waiting: 1, working: 1, updatedAt: .now)
    }
#endif
