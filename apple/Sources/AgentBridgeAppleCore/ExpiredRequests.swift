/// A request can still get one response after the caller timed out. Keep a
/// bounded window per connection, sized for one full outbound queue. An
/// older or repeated response is invalid.
struct ExpiredRequests {
    private var ids: [Int] = []

    mutating func record(_ id: Int) {
        if ids.count == 256 {
            ids.removeFirst()
        }
        ids.append(id)
    }

    mutating func consume(_ id: Int) -> Bool {
        guard let index = ids.firstIndex(of: id) else { return false }
        ids.remove(at: index)
        return true
    }
}
