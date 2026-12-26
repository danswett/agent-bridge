#if DEBUG
    import AgentBridgeAppleCore
    @testable import AgentBridgeClientState
    import Testing

    @MainActor
    @Suite(.timeLimit(.minutes(1)))
    struct SessionRenameTests {
        private func preview(refusing: Bool = false) -> (HostStore, AsyncStream<BridgeSession>) {
            let fixture = PreviewHost()
            let host = HostStore(id: "preview", name: "Fixture", isLocal: false) {
                let channel = await fixture.connect()
                guard refusing else { return channel }
                return HostTransport(messages: channel.messages, send: { request, timeout in
                    if request.op == "session.title" { throw RelayError.hostRefused }
                    return try await channel.send(request, timeout)
                }, close: channel.close, peerKey: channel.peerKey)
            }
            // The receipt and the session upsert arrive independently.
            let updates = AsyncStream<BridgeSession>.makeStream()
            host.onSessionsChanged = { _, sessions, _ in
                if let target = sessions.first(where: { $0.id == "preview-build" }) {
                    updates.continuation.yield(target)
                }
            }
            host.start()
            return (host, updates.stream)
        }

        @Test func savingAndClearingANamePreservesTheOriginalAndRejectsAnOutdatedEditor() async throws {
            let (host, updates) = preview()
            defer { host.stop() }
            var changes = updates.makeAsyncIterator()
            let original = try #require(await changes.next())
            let rename = try #require(SessionRename(SessionEntry(session: original, host: host)))
            try await rename.save("  Release notes  ", on: [host])
            let saved = try #require(await changes.next())
            #expect(saved.displayTitle == "Release notes")
            #expect(saved.title == "Release notes")
            #expect(saved.originalTitle == original.title)

            await #expect(throws: BridgeOperationError("The name changed on another device. Reopen Rename to see it.")) {
                try await rename.save("Stale edit", on: [host])
            }
            let clear = try #require(SessionRename(SessionEntry(session: saved, host: host)))
            try await clear.save("   ", on: [host])
            let cleared = try #require(await changes.next())
            #expect(cleared.displayTitle == nil)
            #expect(cleared.title == original.title)
        }

        @Test func anOpenRenameCannotFollowARemovedDisconnectedOrReconnectedHost() async throws {
            let (host, updates) = preview()
            defer { host.stop() }
            var changes = updates.makeAsyncIterator()
            let session = try #require(await changes.next())
            let entry = SessionEntry(session: session, host: host)
            let rename = try #require(SessionRename(entry))
            #expect(SessionRename(SessionEntry(session: session, host: host, ended: true)) == nil)
            let changed = BridgeOperationError("The session or connection changed. Reopen Rename to try again.")
            await #expect(throws: changed) { try await rename.save("Removed", on: []) }
            host.stop()
            #expect(SessionRename(entry) == nil)
            await #expect(throws: changed) { try await rename.save("Offline", on: [host]) }

            let replacement = PreviewHost()
            host.reconnect { await replacement.connect() }
            let reconnected = try #require(await changes.next())
            #expect(SessionRename(SessionEntry(session: reconnected, host: host)) != nil)
            await #expect(throws: changed) { try await rename.save("Stale", on: [host]) }
        }

        @Test func aRefusedRenameLeavesTheVisibleNameAlone() async throws {
            let (host, updates) = preview(refusing: true)
            defer { host.stop() }
            var changes = updates.makeAsyncIterator()
            let session = try #require(await changes.next())
            let rename = try #require(SessionRename(SessionEntry(session: session, host: host)))
            let refused = BridgeOperationError("The machine refused the rename. Check that this device can rename sessions there.")
            await #expect(throws: refused) { try await rename.save("Denied", on: [host]) }
            #expect(host.sessions.first { $0.id == session.id }?.title == session.title)
        }
    }
#endif
