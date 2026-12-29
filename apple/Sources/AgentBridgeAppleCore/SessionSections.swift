import Foundation

/// A group's header and the rows under it. count: its members (under Needs you's filter, the rows
/// kept); needs: its members that ask something; expanded: whether its rows show.
public struct SessionSectionGroup: Sendable, Equatable {
    public let group: SessionGroup
    public let count: Int
    public let needs: Int
    public let expanded: Bool
    public let rows: [SessionOrderEntry]
}

/// The list as drawn: Pinned, then each group in list order, then the rows in no group. headed:
/// whether the sections carry headings, once anything is pinned or any group exists.
public struct SessionSections: Sendable, Equatable {
    public let pinned: [SessionOrderEntry]
    public let groups: [SessionSectionGroup]
    public let sessions: [SessionOrderEntry]
    public let headed: Bool
}

public extension SessionOrder {
    /// As MainViewModel.Sectioned on Windows. A collapsed group lists only the rows that need you and
    /// the session open. needsYou: Needs you's filter, the rows it keeps; under it only groups holding
    /// a kept row show, open, with the kept rows, and a group's kept collapse is left as it was.
    func sections(
        _ arrangement: SessionArrangement,
        open: String? = nil,
        needsYou: ((SessionOrderEntry) -> Bool)? = nil
    ) -> SessionSections {
        let kept = needsYou ?? { _ in true }
        let rest = arrangement.sessions
        var sections: [SessionSectionGroup] = []
        for group in groups {
            let members = rest.filter { groupOf($0.key) == group.id }
            let needs = members.filter { $0.session.question != nil }.count
            if needsYou != nil {
                let rows = members.filter(kept)
                if !rows.isEmpty {
                    sections.append(SessionSectionGroup(group: group, count: rows.count, needs: needs,
                                                        expanded: true, rows: rows))
                }
                continue
            }
            let folded = isGroupCollapsed(group.id)
            let rows = members.filter { !folded || $0.session.question != nil || $0.key == open }
            sections.append(SessionSectionGroup(group: group, count: members.count, needs: needs,
                                                expanded: !folded, rows: rows))
        }
        return SessionSections(
            pinned: arrangement.pinned.filter(kept), groups: sections,
            sessions: rest.filter { groupOf($0.key) == nil && kept($0) },
            headed: !arrangement.pinned.isEmpty || !groups.isEmpty
        )
    }
}
