#if DEBUG
    import AgentBridgeAppleCore
    import Foundation

    /// Disposable in-process UI fixture. It opens no socket and never reaches a host.
    actor PreviewHost {
        private let stream = AsyncThrowingStream<BridgeEnvelope, any Error>.makeStream()
        private var sequence = 0
        private var attachments = Set<String>()
        private let previewQueued = ProcessInfo.processInfo.arguments.contains("--preview-queued")
        private var queuedReply: (session: String, request: String, text: String, at: Date)?
        /// A launch can recreate the same demo ID. Keep its override independent
        /// of the agent's title, just as the host does across session updates.
        private var displayTitles: [String: JSONValue] = [:]

        /// Live updates and history must identify the same turn and response.
        private struct Turn {
            let id: String
            let at: String
            let prompt: String
            let response: String

            var activity: [String: JSONValue] {
                ["turn": .string(id), "userMessage": .string(prompt), "responseTurn": .string(id),
                 "responseId": .string(id + "-reply"), "response": .string(response)]
            }

            var history: JSONValue {
                .object(["id": .string(id), "at": .string(at), "kind": .string("user"),
                         "prompt": .object(["text": .string(prompt)]),
                         "parts": .array([.object(["id": .string(id + "-reply"), "at": .string(at),
                                                   "kind": .string("response"), "text": .string(response)])])])
            }
        }

        private var conversations: [String: [Turn]] = [
            "preview-review": [
                Turn(id: "review-1", at: "2026-11-02T21:00:00Z", prompt: "Which Apple clients are ready for review?",
                     response: "## Ready for review\n\nThe native clients now share **encrypted connections**, session actions, and machine views.\n\n- macOS workbench\n- iPhone and iPad layouts\n- Capability-gated controls"),
            ],
            "preview-build": [
                Turn(id: "build-1", at: "2026-11-02T20:49:00Z", prompt: "How can we test the Apple clients against the host without a live connection?",
                     response: "The repository includes sample requests and responses in `docs/protocol/vectors`. We can replay them in memory on **Mac, iPhone, and iPad**."),
                Turn(id: "build-2", at: "2026-11-02T20:53:00Z", prompt: "Start with replies. What happens if a connection drops right after I press Send?",
                     response: "If the host received the message, sending a fresh request could deliver it twice. A retry needs to reuse the original request ID.\n\nI added a test that drops the first receipt and compares the two requests."),
                Turn(id: "build-3", at: "2026-11-02T20:58:00Z", prompt: "Run the compatibility tests and check that my next draft survives a retry.",
                     response: "The **reply tests passed**. I checked two cases.\n\n- Retrying sends the same request ID.\n- Text you add while waiting stays in the composer.\n\nI’m running the encrypted channel tests now."),
            ],
        ]

        private let delegates: [JSONValue] = {
            let json = #"""
            [
              {"id":"preview-layout","kind":"background","name":"Review native layouts","task":"Check the Mac, iPhone and iPad workbenches.","model":"Demo model","status":"working","startedAt":"2026-11-02T21:00:00Z","line":"Checking navigation and readable tool rows.","response":"## Layout review\n\nThe clients use native navigation and shared session state.\n\n| Client | Review |\n| --- | --- |\n| macOS | Sidebar and keyboard controls |\n| iPhone | Compact navigation |\n| iPad | Sidebar and inspector |","reasoning":"Keep the **main agent** and each delegate clearly attributed.","currentTool":{"id":"layout-current","name":"inspect","summary":"Reviewing the compact layout","status":"running","startedAt":"2026-11-02T21:01:00Z"},"history":[{"id":"layout-test","name":"swift test","summary":"Presentation fixtures passed","status":"done","startedAt":"2026-11-02T21:00:00Z","endedAt":"2026-11-02T21:00:03Z"}]},
              {"id":"preview-nested","parent":"preview-layout","kind":"task","name":"Check accessibility labels","task":"Review control labels and delegate attribution.","status":"ended","outcome":"done","startedAt":"2026-11-02T21:00:10Z","endedAt":"2026-11-02T21:00:20Z","line":"Every delegate stays explicitly labelled.","response":"The fixture's controls have descriptive labels. Full VoiceOver acceptance remains pending."},
              {"id":"preview-crypto","kind":"task","name":"Check protocol vectors","task":"Compare encrypted transport fixtures.","status":"ended","outcome":"done","startedAt":"2026-11-02T20:59:00Z","endedAt":"2026-11-02T21:00:00Z","line":"Protocol fixtures passed.","response":"The local cryptographic vectors match the upstream .NET and WebCrypto fixtures. This is a **demo response**."}
            ]
            """#
            return (try? JSONDecoder().decode([JSONValue].self, from: Data(json.utf8))) ?? []
        }()

        private var sessions: [JSONValue] = {
            let json = #"""
            [
              {"id":"preview-review","title":"Review the Apple clients","agent":"claude","status":"waiting","repository":"example/agent-bridge","branch":"apple-parity","updatedAt":"2026-11-02T21:00:00Z","question":{"id":"preview-question","kind":"form","message":"Which client should receive the next visual review?","fields":[{"name":"platform","title":"Client","type":"choice","required":true,"allowOther":true,"options":[{"value":"mac","label":"macOS (Recommended)"},{"value":"ipad","label":"iPadOS"}]}]}},
              {"id":"preview-build","title":"Build protocol compatibility tests","agent":"codex","model":"GPT-5 Codex","status":"working","repository":"example/agent-bridge","updatedAt":"2026-11-02T20:58:00Z","activity":{"currentTool":{"name":"swift test","summary":"Running protocol fixtures","status":"running"}}}
            ]
            """#
            return (try? JSONDecoder().decode([JSONValue].self, from: Data(json.utf8))) ?? []
        }()

        func connect() -> HostTransport {
            HostTransport(messages: stream.stream, send: { request, _ in try await self.respond(request) }, close: { await self.close() }, peerKey: nil)
        }

        private func close() {
            stream.continuation.finish()
        }

        private func emit(_ event: String, _ data: JSONValue) throws {
            sequence += 1
            let payload = event == "session.upsert" ? withDisplayTitle(data) : data
            try stream.continuation.yield(envelope(.object(["ev": .string(event), "seq": .number(Double(sequence)), "data": payload])))
        }

        private func withDisplayTitle(_ session: JSONValue) -> JSONValue {
            guard let id = session["id"]?.string, let title = displayTitles[id], case var .object(fields) = session else { return session }
            fields["displayTitle"] = title
            return .object(fields)
        }

        private func envelope(_ json: JSONValue) throws -> BridgeEnvelope {
            try JSONDecoder().decode(BridgeEnvelope.self, from: JSONEncoder().encode(json))
        }

        private func objectFields(_ value: JSONValue?) -> [String: JSONValue] {
            guard let value, case let .object(fields) = value else { return [:] }
            return fields
        }

        private func history(_ request: BridgeRequest) throws -> JSONValue {
            guard let id = request.data["id"]?.string, let turns = conversations[id], let first = turns.first else {
                return .object(["missing": .bool(true)])
            }
            var end = turns.count
            if let cursor = request.data["before"] {
                guard let index = turns.firstIndex(where: { $0.id == cursor.string }) else { return .object(["stale": .bool(true)]) }
                end = index
            }
            guard let limit = Int(exactly: request.data["limit"]?.number ?? 20), (1 ... 50).contains(limit) else {
                throw RelayError.hostRefused
            }
            let start = max(0, end - limit)
            var page: [String: JSONValue] = ["turns": .array(turns[start ..< end].map(\.history))]
            if start > 0 {
                page["before"] = .string(turns[start].id)
            } else {
                page["start"] = .object(["at": .string(first.at)])
            }
            return .object(page)
        }

        private func queueSnapshot(for session: String) -> JSONValue {
            var messages: [JSONValue] = []
            if let reply = queuedReply, reply.session == session {
                var preview = ""
                for character in reply.text {
                    guard !character.isNewline, preview.utf8.count + character.utf8.count <= 160 else { break }
                    preview.append(character)
                }
                messages.append(.object([
                    "request": .string(reply.request), "sender": .string("Demo client"),
                    "queuedAt": .string(reply.at.ISO8601Format()), "ageSeconds": .number(max(0, floor(-reply.at.timeIntervalSinceNow))),
                    "priority": .string("normal"), "sizeBytes": .number(Double(reply.text.utf8.count)), "preview": .string(preview),
                ]))
            }
            return .object(["available": .bool(true), "durable": .bool(true), "count": .number(Double(messages.count)),
                            "messages": .array(messages), "truncated": .bool(false)])
        }

        private func respond(_ request: BridgeRequest) throws -> BridgeEnvelope {
            let result: JSONValue
            var updatedSession: JSONValue?
            switch request.op {
            case "hello": result = .object(["protocol": .number(1), "machine": .object(["id": .string("preview"), "name": .string("Demo machine"), "instance": .string("preview-only")]),
                                            "capabilities": .array(["sessions.read", "sessions.history", "sessions.answer", "sessions.reply", "sessions.attach", "sessions.stop", "sessions.launch", "usage"].map(JSONValue.string))])
            case "sessions.subscribe": result = .object([:])
            case "usage.subscribe" where previewQueued: throw RelayError.hostRefused
            case "usage.get", "usage.subscribe": result = .object(["agents": .array([])])
            case "session.history": result = try history(request)
            case "session.title":
                guard let id = request.data["id"]?.string, let text = request.data["title"]?.string,
                      let session = sessions.first(where: { $0["id"]?.string == id }) else { throw RelayError.hostRefused }
                let title = try SessionTitle.normalized(text)
                let displayTitle: JSONValue = title.isEmpty ? .null : .string(title)
                displayTitles[id] = displayTitle
                updatedSession = session
                result = .object(["id": .string(id), "displayTitle": displayTitle])
            case "attachment.start":
                // Acknowledge metadata immediately so the demo never receives file contents.
                guard let id = request.data["attachment"]?.string, let size = request.data["size"] else { throw RelayError.hostRefused }
                attachments.insert(id)
                result = .object(["received": size, "complete": .bool(true)])
            case "attachment.discard":
                let discarded = attachments.remove(request.data["attachment"]?.string ?? "") != nil
                result = .object(["discarded": .bool(discarded)])
            case "session.get":
                let base = sessions.first { $0["id"] == request.data["id"] } ?? .object([:])
                if let agent = request.data["agent"]?.string {
                    result = base["id"]?.string == "preview-build" ? delegates.first { $0["id"]?.string == agent } ?? .null : .null
                } else if case var .object(fields) = base {
                    var activity = objectFields(fields["activity"])
                    activity["history"] = .array([.object(["id": .string("preview-tool"), "name": .string("swift test"), "status": .string("done"),
                                                           "summary": .string("Protocol fixtures passed"), "startedAt": .string("2026-11-02T21:00:00Z"),
                                                           "endedAt": .string("2026-11-02T21:00:03Z")])])
                    fields["activity"] = .object(activity)
                    if previewQueued, request.data["include"]?.string == "queue", let id = fields["id"]?.string {
                        fields["queue"] = queueSnapshot(for: id)
                    }
                    result = withDisplayTitle(.object(fields))
                } else {
                    result = base
                }
            case "launch.options": result = .object(["agents": .array([.object(["id": .string("codex"), "kind": .string("codex"), "label": .string("Codex"), "models": .array([.string("default")])])]),
                                                     "workspaces": .array([.object(["label": .string("Example project"), "path": .string("/example/project")])]),
                                                     "defaults": .object(["agent": .string("codex"), "workspace": .string("Example project")])])
            case "session.launch": result = .object(["outcome": .string("started"), "session": .string("preview-new"), "reason": .string("Simulated launch. No process was started.")])
            case "session.stop":
                result = request.data["confirm"] == nil ? .object(["outcome": .string("confirm"), "confirm": .string("preview-confirm"), "confirmSeconds": .number(30)]) : .object(["outcome": .string("ended"), "reason": .string("Simulated stop. No process was stopped.")])
            case "session.answer": result = .object(["outcome": .string("delivered"), "reason": .string("Simulated delivery. No keys were sent.")])
            case "session.reply":
                guard let id = request.data["id"]?.string, let requestID = request.data["request"]?.string,
                      let index = sessions.firstIndex(where: { $0["id"]?.string == id }),
                      case var .object(fields) = sessions[index], fields["question"] == nil || fields["question"] == .null
                else {
                    result = .object(["outcome": .string("stale")])
                    break
                }
                if conversations[id]?.contains(where: { $0.id == requestID }) != true {
                    // A retry of the same queued request must not look like a
                    // fresh delivery or advance the transcript.
                    let text = request.data["text"]?.string ?? ""
                    if previewQueued, queuedReply == nil || (queuedReply?.session == id && queuedReply?.request == requestID) {
                        if queuedReply == nil { queuedReply = (id, requestID, text, Date()) }
                        result = .object(["outcome": .string("queued")])
                        break
                    }
                    let files = request.data["attachments"]?.array?.compactMap { $0["id"]?.string } ?? []
                    guard attachments.isSuperset(of: files) else {
                        result = .object(["outcome": .string("refused")])
                        break
                    }
                    attachments.subtract(files)
                    let turn = Turn(id: requestID, at: Date().ISO8601Format(), prompt: text.isEmpty ? "Sent an attachment" : text,
                                    response: "I’ve added your message to this **demo conversation**. No live agent received it.")
                    conversations[id, default: []].append(turn)
                    var activity = turn.activity
                    activity["background"] = fields["activity"]?["background"]
                    fields["activity"] = .object(activity)
                    fields["updatedAt"] = .string(turn.at)
                    sessions[index] = .object(fields)
                    updatedSession = sessions[index]
                }
                result = .object(["outcome": .string("delivered"), "reason": .string("Simulated delivery. No keys were sent.")])
            default: result = .null
            }
            let response = try envelope(.object(["re": .number(Double(request.id)), "ok": .bool(true), "result": result]))
            stream.continuation.yield(response)
            if request.op == "sessions.subscribe" {
                if let index = sessions.firstIndex(where: { $0["id"]?.string == "preview-build" }), case var .object(fields) = sessions[index] {
                    fields["subagents"] = .array(delegates.map { full in
                        .object(objectFields(full).filter { !["response", "responseTruncated", "reasoning", "history"].contains($0.key) })
                    })
                    var activity = objectFields(fields["activity"])
                    activity["background"] = .object(["agents": .number(1), "shells": .number(1)])
                    fields["activity"] = .object(activity)
                    sessions[index] = .object(fields)
                }
                for index in sessions.indices {
                    if case var .object(fields) = sessions[index], let id = fields["id"]?.string, let latest = conversations[id]?.last {
                        var activity = objectFields(fields["activity"])
                        activity.merge(latest.activity) { _, new in new }
                        fields["activity"] = .object(activity)
                        sessions[index] = .object(fields)
                    }
                    try emit("session.upsert", sessions[index])
                }
                try emit("sessions.synced", .object([:]))
            }
            if let updatedSession { try emit("session.upsert", updatedSession) }
            if request.op == "session.answer", let index = sessions.firstIndex(where: { $0["id"] == request.data["id"] }), case var .object(fields) = sessions[index] {
                fields["question"] = .null; fields["status"] = .string("working")
                sessions[index] = .object(fields)
                try emit("session.upsert", sessions[index])
            }
            if request.op == "session.launch" {
                let turn = Turn(id: UUID().uuidString, at: Date().ISO8601Format(), prompt: request.data["prompt"]?.string ?? "",
                                response: "This is a **simulated session** for reviewing the client. No process was started.")
                conversations["preview-new"] = [turn]
                let session: JSONValue = .object(["id": .string("preview-new"), "title": .string("New demo session"),
                                                  "agent": .string("codex"), "status": .string("idle"),
                                                  "repository": .string("example/project"),
                                                  "activity": .object(turn.activity)])
                sessions.removeAll { $0["id"] == .string("preview-new") }
                sessions.append(session)
                try emit("session.upsert", session)
            }
            if request.op == "session.stop", request.data["confirm"] != nil, let id = request.data["id"]?.string {
                conversations.removeValue(forKey: id)
                sessions.removeAll { $0["id"]?.string == id }
                try emit("session.remove", .object(["id": .string(id)]))
            }
            return response
        }
    }
#endif
