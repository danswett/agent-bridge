import Foundation

/// When the role seats are read (#4977 R9), as Fleet.ReadSeatsSoon in src/AgentBridge.App/Machines.cs
/// and readSeats in pwa/js/main.js: a second after a trigger, so a burst of session changes is one read,
/// and once more if another trigger comes while a read runs. A read that fails, or a relay that doesn't
/// offer seats (nil), keeps the holders as they were.
@MainActor
public final class RoleSeatReads {
    public static let delay = Duration.seconds(1)

    private let delay: Duration
    private let read: @MainActor () async throws -> [String: String]?
    private let apply: @MainActor ([String: String]) -> Void
    private var task: Task<Void, Never>?
    private var due = false

    /// read: the relay's seat read, session id to role id. apply: what takes the holders read.
    public init(delay: Duration = RoleSeatReads.delay,
                read: @escaping @MainActor () async throws -> [String: String]?,
                apply: @escaping @MainActor ([String: String]) -> Void)
    {
        self.delay = delay
        self.read = read
        self.apply = apply
    }

    /// Reads the seats a delay from now, or after the read now running.
    public func soon() {
        due = true
        guard task == nil else { return }
        task = Task { [weak self] in await self?.run() }
    }

    /// Stops what is scheduled or running, as a relay connection ends; its result is never applied.
    public func cancel() {
        task?.cancel()
        task = nil
        due = false
    }

    private func run() async {
        while due {
            do { try await Task.sleep(for: delay) } catch { return }
            due = false
            let holders = try? await read()
            guard !Task.isCancelled else { return }
            if let holders {
                apply(holders)
            }
        }
        if !Task.isCancelled {
            task = nil
        }
    }
}
