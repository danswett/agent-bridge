#if os(macOS)
    import AgentBridgeAppleCore
    import Foundation

    enum MacAgent: String, CaseIterable, Identifiable {
        case codex = "Codex"
        case claude = "Claude Code"
        var id: Self { self }

        var executable: URL? {
            let name = self == .codex ? "codex" : "claude"
            let directories = [
                FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent(".local/bin").path,
                "/opt/homebrew/bin", "/usr/local/bin", "/Applications/Codex.app/Contents/Resources",
                "/Applications/ChatGPT.app/Contents/Resources/codex-cli/CodexCLI.app/Contents/MacOS",
            ]
            return directories.map { URL(filePath: $0).appendingPathComponent(name) }.first {
                FileManager.default.isExecutableFile(atPath: $0.path) && (try? $0.resourceValues(forKeys: [.isDirectoryKey]).isDirectory) == false
            }
        }

        func arguments(for session: UUID?, allowEdits: Bool = false) -> [String] {
            let resume = session?.uuidString.lowercased()
            switch self {
            case .codex:
                return ["exec", "--sandbox", allowEdits ? "workspace-write" : "read-only", "--json"] + (resume.map { ["resume", $0] } ?? []) + ["-"]
            case .claude:
                return ["-p", "--output-format", "stream-json", "--verbose", "--permission-mode", allowEdits ? "acceptEdits" : "plan"] + (resume.map { ["--resume", $0] } ?? [])
            }
        }
    }

    /// Keep only the CLI's session receipt and authored response. Tool output,
    /// stderr and JSON diagnostics may contain private environment details.
    struct MacAgentTurn {
        let agent: MacAgent
        private let expected: UUID?
        private(set) var session: UUID?
        private(set) var response = ""
        private(set) var completed = false
        private(set) var failed = false

        init(_ agent: MacAgent, resuming: UUID? = nil) {
            self.agent = agent
            expected = resuming
        }

        mutating func receive(_ line: String) {
            guard !failed, let event = try? JSONDecoder().decode(JSONValue.self, from: Data(line.utf8)) else { return }
            switch (agent, event["type"]?.string) {
            case (.codex, "thread.started"):
                bind(event["thread_id"]?.string)
            case (.codex, "item.completed"):
                guard session != nil else { failed = true; return }
                if event["item"]?["type"]?.string == "agent_message", let message = event["item"]?["text"]?.string {
                    response = message
                }
            case (.codex, "turn.completed"):
                guard session != nil else { failed = true; return }
                completed = true
            case (.codex, "turn.failed"): failed = true
            case (.claude, "system") where event["subtype"]?.string == "init":
                bind(event["session_id"]?.string)
            case (.claude, "result"):
                bind(event["session_id"]?.string)
                guard !failed, event["is_error"]?.bool == false, let message = event["result"]?.string else { failed = true; return }
                response = message
                completed = true
            default: break
            }
        }

        private mutating func bind(_ id: String?) {
            guard let id, let uuid = UUID(uuidString: id),
                  expected == nil || expected == uuid, session == nil || session == uuid
            else {
                failed = true
                return
            }
            session = uuid
        }
    }

    enum LocalAgentGate {
        /// Fail closed beside the earlier bridge, including its supervisor during
        /// daemon restarts. Never collect process arguments or depend on a PID file.
        static func available() async -> Bool {
            await Task.detached {
                let probe = Process()
                probe.executableURL = URL(filePath: "/usr/bin/pgrep")
                probe.arguments = ["-u", String(getuid()), "-if", #"agent-bridge-(daemon|supervisor)\.ps1|agent-ha-bridge.*(daemon|supervisor)"#]
                probe.standardOutput = FileHandle.nullDevice
                probe.standardError = FileHandle.nullDevice
                do { try probe.run() } catch { return false }
                probe.waitUntilExit()
                return probe.terminationReason == .exit && probe.terminationStatus == 1
            }.value
        }
    }
#endif
