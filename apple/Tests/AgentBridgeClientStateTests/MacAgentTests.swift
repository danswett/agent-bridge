#if os(macOS)
    @testable import AgentBridgeClientState
    import Foundation
    import Testing

    @Test func macAgentFileEditsRequireOptInForNewAndResumedTurns() {
        for id in [nil, UUID()] {
            #expect(MacAgent.codex.arguments(for: id).contains("read-only"))
            #expect(MacAgent.claude.arguments(for: id).contains("plan"))
            #expect(MacAgent.codex.arguments(for: id, allowEdits: true).contains("workspace-write"))
            #expect(MacAgent.claude.arguments(for: id, allowEdits: true).contains("acceptEdits"))
        }
    }

    @Test func codexKeepsTheExactThreadAndDoesNotRenderCommandOutput() throws {
        var turn = MacAgentTurn(.codex)
        turn.receive(#"{"type":"thread.started","thread_id":"0199a213-81c0-7800-8aa1-bbab2a035a53"}"#)
        turn.receive(#"{"type":"item.completed","item":{"type":"command_execution","text":"private"}}"#)
        #expect(turn.response.isEmpty)
        turn.receive(#"{"type":"item.completed","item":{"type":"agent_message","text":"Done"}}"#)
        turn.receive(#"{"type":"turn.completed"}"#)
        #expect(turn.completed && !turn.failed)
        #expect(turn.response == "Done")
        let session = try #require(turn.session)
        #expect(MacAgent.codex.arguments(for: session).suffix(3) == ["resume", "0199a213-81c0-7800-8aa1-bbab2a035a53", "-"])
    }

    @Test func aCodexResumeNeedsItsOwnMatchingReceiptBeforeShowingText() {
        let expected = UUID()
        for id in [nil, UUID(), expected] {
            var turn = MacAgentTurn(.codex, resuming: expected)
            if let id {
                turn.receive(#"{"type":"thread.started","thread_id":"\#(id)"}"#)
            }
            turn.receive(#"{"type":"item.completed","item":{"type":"agent_message","text":"Hello"}}"#)
            turn.receive(#"{"type":"turn.completed"}"#)
            #expect(turn.completed == (id == expected))
            #expect(turn.failed == (id != expected))
            #expect(turn.response == (id == expected ? "Hello" : ""))
        }
    }

    @Test func claudeOnlyResumesAValidMatchingIdentifier() {
        let id = UUID()
        var turn = MacAgentTurn(.claude, resuming: id)
        turn.receive(#"{"type":"result","session_id":"\#(id)","is_error":false,"result":"Hello"}"#)
        #expect(turn.completed && turn.response == "Hello")
        #expect(MacAgent.claude.arguments(for: id).suffix(2) == ["--resume", id.uuidString.lowercased()])
        for invalid in [UUID().uuidString, "--last", "/tmp/other"] {
            var mismatched = MacAgentTurn(.claude, resuming: id)
            mismatched.receive(#"{"type":"result","session_id":"\#(invalid)","is_error":false,"result":"Other"}"#)
            #expect(mismatched.failed && mismatched.response.isEmpty)
            #expect(mismatched.session == nil)
        }
    }
#endif
