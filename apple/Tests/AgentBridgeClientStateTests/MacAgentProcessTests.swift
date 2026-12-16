#if os(macOS)
    @testable import AgentBridgeClientState
    import Foundation
    import Testing

    @MainActor
    @Suite(.timeLimit(.minutes(1)))
    struct MacAgentProcessTests {
        private let directory = FileManager.default.temporaryDirectory

        @Test func promptsLargerThanAPipeRoundTripAsLiteralLinesIncludingTheLastUnterminatedLine() async throws {
            let large = String(repeating: "🟢", count: 60000)
            let prompt = "first\r\n\n\(large)\n$(echo nope)"
            var received: [String] = []
            let status = try await MacAgentProcess().run(executable: URL(filePath: "/bin/cat"), directory: directory,
                                                         arguments: [], input: prompt) { received.append($0) }
            #expect(status == 0)
            #expect(received == ["first", "", large, "$(echo nope)"])
        }

        @Test func theChildReceivesTheSelectedDirectoryAndAgentGuard() async throws {
            let runner = MacAgentProcess()
            var received: [String] = []
            for command in [("/bin/pwd", ["-P"]), ("/usr/bin/printenv", ["AGENT_BRIDGE_SESSION"])] {
                let status = try await runner.run(executable: URL(filePath: command.0), directory: directory,
                                                  arguments: command.1, input: "") { received.append($0) }
                #expect(status == 0)
            }
            // pwd -P may spell /var as /private/var. Compare the selected folder itself.
            let path = try #require(received.first)
            let identity = try directory.resourceValues(forKeys: [.fileResourceIdentifierKey]).fileResourceIdentifier
            let actual = try URL(filePath: path).resourceValues(forKeys: [.fileResourceIdentifierKey]).fileResourceIdentifier
            #expect(try #require(identity).isEqual(actual))
            #expect(received.dropFirst() == ["launched"])
        }

        @Test func anOversizedLineIsRejectedBeforeAnyPrefixReachesTheParser() async throws {
            do {
                _ = try await MacAgentProcess().run(executable: URL(filePath: "/bin/cat"), directory: directory, arguments: [],
                                                    input: String(repeating: "a", count: 1024 * 1024 + 1))
                { _ in
                    Issue.record("Partial line delivered")
                }
                Issue.record("Oversized output accepted")
            } catch MacAgentProcess.Failure.outputLimit {}
        }

        @Test func stoppingMidChunkDoesNotDeliverAdditionalLines() async throws {
            let runner = MacAgentProcess()
            var count = 0
            do {
                _ = try await runner.run(executable: URL(filePath: "/usr/bin/yes"), directory: directory, arguments: [], input: "") { _ in
                    count += 1
                    runner.stop()
                }
                Issue.record("Stopped process reported success")
            } catch is CancellationError {}
            #expect(count == 1)
        }

        @Test func aSecondTurnCannotReplaceTheRunningChildAndCancellationReleasesIt() async throws {
            let runner = MacAgentProcess()
            let started = AsyncStream<Void>.makeStream(bufferingPolicy: .bufferingOldest(1))
            let child = Task {
                defer { started.continuation.finish() }
                return try await runner.run(executable: URL(filePath: "/usr/bin/yes"), directory: directory, arguments: [], input: "") { _ in
                    started.continuation.yield(())
                }
            }
            defer { child.cancel() }
            for await _ in started.stream { break }
            do {
                _ = try await runner.run(executable: URL(filePath: "/usr/bin/true"), directory: directory, arguments: [], input: "") { _ in }
                Issue.record("Concurrent child accepted")
            } catch MacAgentProcess.Failure.busy {}
            child.cancel()
            do {
                _ = try await child.value
                Issue.record("Cancellation ignored")
            } catch is CancellationError {}
            let status = try await runner.run(executable: URL(filePath: "/usr/bin/false"), directory: directory, arguments: [], input: "") { _ in }
            #expect(status == 1)
        }
    }
#endif
