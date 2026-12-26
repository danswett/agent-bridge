@testable import AgentBridgeAppleCore
import Foundation
import Testing

private actor ControlRelay: RelaySocket {
    enum Behavior: Sendable { case automatic, reversePair, silent, wrongType, refused }
    var behavior: Behavior
    let blobMaximum: Int?
    /// The seats a seat read answers with; nil when the relay doesn't offer roleSeatsV1.
    let seats: JSONValue?
    private var incoming: [RelaySocketMessage] = []
    private var waiter: CheckedContinuation<RelaySocketMessage, any Error>?
    private var client = ""
    private(set) var controls: [JSONValue] = []
    /// Record requests as sent, and the records a compare-and-swap keeps by kind/id.
    private(set) var texts: [String] = []
    private var records: [String: (version: Int64, body: Data)] = [:]
    private var corruptBodies = false
    private var bareResults = false
    private(set) var closed = false
    private let ephemeral = NoiseKeyPair()
    private var clientPublicKey = Data()
    let account = RelayAccount(token: "fixture-token", accountId: "fixture-account", login: "fixture")

    init(behavior: Behavior = .automatic, blobMaximum: Int? = 1_048_576, seats: JSONValue? = nil) {
        self.behavior = behavior
        self.blobMaximum = blobMaximum
        self.seats = seats
    }

    func send(_ message: RelaySocketMessage) throws {
        guard case let .text(text) = message else { throw RelayError.invalidMessage }
        let json = try JSONDecoder().decode(JSONValue.self, from: Data(text.utf8))
        switch json["t"]?.string {
        case "hello":
            clientPublicKey = try RelayWire.unhex(json["pub"]!.string!)
            client = try RelayWire.deviceID(publicKey: clientPublicKey)
            try push(["t": .string("challenge"), "eph": .string(RelayWire.hex(ephemeral.publicKey)),
                      "nonce": .string(RelayWire.hex(Data(repeating: 0x54, count: 32))), "account": .string(account.accountId)])
        case "proof":
            let mac = try RelayWire.proofMAC(sharedSecret: ephemeral.sharedSecret(with: clientPublicKey), nonce: Data(repeating: 0x54, count: 32), accountID: account.accountId)
            #expect(json["mac"] == .string(RelayWire.hex(mac)))
            var ready: [String: JSONValue] = ["t": .string("ready"), "device": .string(client)]
            ready["blobs"] = blobMaximum.map { .object(["max": .number(Double($0))]) } ?? .null
            if seats != nil {
                ready["capabilities"] = .array([.string("relayV2"), .string(RoleSeats.capability)])
            }
            try push(ready)
        case "blob-put", "blob-delete", "forget", "seat-read":
            controls.append(json)
            switch behavior {
            case .automatic: try respond(json)
            case .reversePair:
                if controls.count == 2 {
                    for control in controls.reversed() {
                        try respond(control)
                    }
                }
            case .silent: break
            case .wrongType: try respond(json, wrongType: true)
            case .refused: try respond(json, refused: true)
            }
        case "records.get", "records.put":
            texts.append(text)
            controls.append(json)
            let wrong = behavior == .wrongType && json["t"] == .string("records.get")
            if behavior != .silent { try pushRecord(json, type: wrong ? "records.put-result" : json["t"]!.string! + "-result") }
        default: throw RelayError.invalidMessage
        }
    }

    func receive() async throws -> RelaySocketMessage {
        if !incoming.isEmpty {
            return incoming.removeFirst()
        }
        if closed {
            throw RelayError.disconnected
        }
        return try await withCheckedThrowingContinuation { waiter = $0 }
    }

    func ping() {}
    func close() {
        closed = true; waiter?.resume(throwing: RelayError.disconnected); waiter = nil
    }

    func setBehavior(_ behavior: Behavior) {
        self.behavior = behavior
    }

    func setCorruptBodies() { corruptBodies = true }
    /// Answers records with neither version nor body, as a malformed relay might.
    func setBareResults() { bareResults = true }
    /// Stores a record as the relay would hold it, past any bound the client enforces on put.
    func seed(kind: String, id: String, body: Data) { records[kind + "/" + id] = (1, body) }

    /// Written with `t` first, as the relay does, so a large get-result is read by its first bytes.
    private func pushRecord(_ control: JSONValue, type: String) throws {
        let key = control["kind"]!.string! + "/" + control["id"]!.string!, current = records[key]
        var fields = ""
        if control["t"] == .string("records.get") {
            fields = current.map { ",\"version\":\($0.version),\"body\":\"\(corruptBodies ? "!" : $0.body.base64EncodedString())\"" } ?? ",\"error\":\"not-found\""
        } else if Int64(control["expectedVersion"]!.number!) != current?.version ?? 0 {
            fields = ",\"error\":\"conflict\",\"version\":\(current?.version ?? 0)"
        } else {
            records[key] = ((current?.version ?? 0) + 1, Data(base64Encoded: control["body"]!.string!)!)
            fields = ",\"version\":\(records[key]!.version)"
        }
        if bareResults { fields = "" }
        let message = RelaySocketMessage.text("{\"t\":\"\(type)\",\"request\":\(Int64(control["request"]!.number!))\(fields)}")
        if let waiter { self.waiter = nil; waiter.resume(returning: message) } else { incoming.append(message) }
    }

    func respondLate() throws {
        if let first = controls.first {
            try respond(first)
        }
    }

    private func respond(_ control: JSONValue, wrongType: Bool = false, refused: Bool = false) throws {
        let type = control["t"] == .string("seat-read") ? "seat-result"
            : control["t"] == .string("forget") ? "forget-result" : "blob-result"
        var value: [String: JSONValue] = ["t": .string(wrongType ? (type == "blob-result" ? "forget-result" : "blob-result") : type), "id": control["id"]!]
        if refused {
            value["error"] = .string("quota")
        }
        if control["t"] == .string("blob-put") {
            value["blob"] = .string("fixture-ticket")
            value["url"] = .string("https://relay.example/blob")
        }
        if control["t"] == .string("seat-read"), !refused {
            value["seats"] = seats
        }
        try push(value)
    }

    private func push(_ value: [String: JSONValue]) throws {
        let message = try RelaySocketMessage.text(String(decoding: JSONEncoder().encode(JSONValue.object(value)), as: UTF8.self))
        if let waiter {
            self.waiter = nil; waiter.resume(returning: message)
        } else {
            incoming.append(message)
        }
    }
}

private func controlFixture(_ socket: ControlRelay) -> RelayBridge {
    RelayBridge(socket: socket, account: socket.account, identity: NoiseKeyPair())
}

@Test func mixedRelayControlsCorrelateOutOfOrderResultsWithoutSharingIDs() async throws {
    let socket = ControlRelay(behavior: .reversePair)
    let relay = controlFixture(socket)
    let events = try await relay.connect()
    let peer = String(repeating: "a", count: 32)
    async let blob = relay.blobPut(recipient: peer, plaintextSize: 300_000)
    async let forget: Void = relay.forget(machineID: peer)
    let (result, _) = try await (blob, forget)
    #expect(result["blob"] == .string("fixture-ticket"))
    let controls = await socket.controls
    #expect(controls.count == 2)
    #expect(Set(controls.compactMap { $0["id"]?.number }).count == 2)
    #expect(controls.first { $0["t"] == .string("blob-put") }?["size"] == .number(524_288))
    withExtendedLifetime(events) {}
    await relay.disconnect()
}

@Test func aRelayWithoutBlobStorageNeverReceivesAnAllocationRequest() async throws {
    let socket = ControlRelay(blobMaximum: nil)
    let relay = controlFixture(socket)
    let events = try await relay.connect()
    await #expect(throws: (any Error).self) { try await relay.blobPut(recipient: String(repeating: "a", count: 32), plaintextSize: 300_000) }
    #expect(await socket.controls.isEmpty)
    #expect(await relay.blobMaximum == 0)
    withExtendedLifetime(events) {}
    await relay.disconnect()
}

@Test func mismatchedRelayControlResponseTypeDisconnectsInsteadOfCompletingTheWrongOperation() async throws {
    let socket = ControlRelay(behavior: .wrongType)
    let relay = controlFixture(socket)
    let events = try await relay.connect()
    await #expect(throws: RelayError.invalidMessage) { try await relay.forget(machineID: String(repeating: "a", count: 32)) }
    await #expect(throws: RelayError.disconnected) { try await relay.forget(machineID: String(repeating: "a", count: 32)) }
    withExtendedLifetime(events) {}
    await relay.disconnect()
}

@Test func cancellingARelayControlDropsItsLateResponseWithoutReplayingOrDisconnecting() async throws {
    let socket = ControlRelay(behavior: .silent)
    let relay = controlFixture(socket)
    let events = try await relay.connect()
    let request = Task { try await relay.forget(machineID: String(repeating: "a", count: 32)) }
    for _ in 0 ..< 200 {
        if await socket.controls.count == 1 {
            break
        }
        try await Task.sleep(for: .milliseconds(5))
    }
    #expect(await socket.controls.count == 1)
    request.cancel()
    await #expect(throws: CancellationError.self) { try await request.value }
    try await socket.respondLate()
    await socket.setBehavior(.automatic)
    try await relay.forget(machineID: String(repeating: "b", count: 32))
    #expect(await socket.controls.count == 2)
    #expect(await socket.closed == false)
    withExtendedLifetime(events) {}
    await relay.disconnect()
}

@Test func aRefusedRelayControlFailsOnlyItsOwnRequest() async throws {
    let socket = ControlRelay(behavior: .refused)
    let relay = controlFixture(socket)
    let events = try await relay.connect()
    await #expect(throws: RelayError.refused("The relay refused this request.")) {
        try await relay.blobPut(recipient: String(repeating: "a", count: 32), plaintextSize: 300_000)
    }
    await socket.setBehavior(.automatic)
    try await relay.forget(machineID: String(repeating: "a", count: 32))
    #expect(await socket.closed == false)
    withExtendedLifetime(events) {}
    await relay.disconnect()
}

@Test func failedBlobUploadCleanupStillDeletesTheTicketWhenItsCallerIsCancelled() async throws {
    let socket = ControlRelay()
    let relay = controlFixture(socket)
    let events = try await relay.connect()
    let cleanup = Task {
        withUnsafeCurrentTask { $0?.cancel() }
        await RelayBlobUpload.cleanup(ticket: "AAAAAAAAAAAAAAAAAAAAAA.AA.AA", relay: relay)
    }
    await cleanup.value
    #expect(await socket.controls.map { $0["t"]?.string } == ["blob-delete"])
    #expect(await socket.closed == false)
    withExtendedLifetime(events) {}
    await relay.disconnect()
}

@Test func blobDeletionTimeoutDoesNotDisconnectOrReplayOtherRelayControls() async throws {
    let socket = ControlRelay(behavior: .silent)
    let relay = controlFixture(socket)
    let events = try await relay.connect()
    await #expect(throws: RelayError.timeout) {
        try await relay.blobDelete(ticket: "AAAAAAAAAAAAAAAAAAAAAA.AA.AA", timeout: .milliseconds(100))
    }
    await socket.setBehavior(.automatic)
    try await relay.forget(machineID: String(repeating: "a", count: 32))
    #expect(await socket.controls.map { $0["t"]?.string } == ["blob-delete", "forget"])
    #expect(await socket.closed == false)
    withExtendedLifetime(events) {}
    await relay.disconnect()
}

/// 64 active seats, the relay's most (TableRoleSeatStore.MaxSeats): a reply past the 4096-byte control bound.
private let fullSeats = JSONValue.array((0 ..< 64).map { (index: Int) -> JSONValue in
    let digits = String(index, radix: 16)
    let hex = String(repeating: "0", count: 12 - digits.count) + digits
    return .object(["roleId": .string("00000000-0000-4000-8000-\(hex)"),
                    "binding": .object(["state": .string("active"),
                                        "holderSessionId": .string("11111111-0000-4000-8000-\(hex)")])])
})

@Test func aRelayWithoutRoleSeatsIsNeverAskedForThem() async throws {
    let socket = ControlRelay()
    let relay = controlFixture(socket)
    let events = try await relay.connect()
    #expect(try await relay.seatRead() == nil)
    #expect(await socket.controls.isEmpty)
    withExtendedLifetime(events) {}
    await relay.disconnect()
}

@Test func aSeatReadReturnsTheHoldersOfAFullSeatResult() async throws {
    let socket = ControlRelay(seats: fullSeats)
    let relay = controlFixture(socket)
    let events = try await relay.connect()
    let holders = try #require(try await relay.seatRead())
    #expect(holders.count == 64)
    #expect(holders["11111111-0000-4000-8000-00000000003f"] == "fixture-account/00000000-0000-4000-8000-00000000003f")
    #expect(await socket.controls.map { $0["t"]?.string } == ["seat-read"])
    #expect(await socket.closed == false)
    withExtendedLifetime(events) {}
    await relay.disconnect()
}

@Test func aRefusedOrUnansweredSeatReadThrowsAndKeepsTheConnection() async throws {
    let socket = ControlRelay(behavior: .refused, seats: .array([]))
    let relay = controlFixture(socket)
    let events = try await relay.connect()
    await #expect(throws: RelayError.refused("The relay refused this request.")) { try await relay.seatRead() }
    await socket.setBehavior(.silent)
    await #expect(throws: RelayError.timeout) { try await relay.seatRead(timeout: .milliseconds(100)) }
    await socket.setBehavior(.automatic)
    #expect(try await relay.seatRead() == [:])
    #expect(await socket.closed == false)
    withExtendedLifetime(events) {}
    await relay.disconnect()
}

@Test func accountRecordsCompareAndSwapSendTheirTypeFirstAndBoundTheBody() async throws {
    let socket = ControlRelay(), relay = controlFixture(socket), events = try await relay.connect()
    #expect(try await relay.recordGet(kind: "manifest", id: "p1") == AccountRecordResult(error: "not-found", version: 0, body: nil))
    #expect(try await relay.recordPut(kind: "manifest", id: "p1", expectedVersion: 0, body: Data("one".utf8)).version == 1)
    #expect(try await relay.recordPut(kind: "manifest", id: "p1", expectedVersion: 0, body: Data("two".utf8)) == AccountRecordResult(error: "conflict", version: 1, body: nil))
    #expect(await socket.texts[...1] == [#"{"t":"records.get","kind":"manifest","id":"p1","request":1}"#, #"{"t":"records.put","kind":"manifest","id":"p1","expectedVersion":0,"body":"b25l","request":2}"#])
    let body = Data(repeating: 0xA5, count: RelayBridge.maximumRecordBody)
    #expect(try await relay.recordPut(kind: "keywrap", id: "a", expectedVersion: 0, body: body).error == nil)
    #expect(try await relay.recordGet(kind: "keywrap", id: "a").body == body)
    await #expect(throws: RelayError.invalidMessage) { try await relay.recordPut(kind: "keywrap", id: "a", expectedVersion: 1, body: body + Data([0])) }
    #expect(await socket.texts.count == 5)
    await socket.setCorruptBodies()
    #expect(try await relay.recordGet(kind: "keywrap", id: "a") == AccountRecordResult(error: "bad-response", version: 0, body: nil))
    #expect(await socket.closed == false)
    withExtendedLifetime(events) {}
    await relay.disconnect()
}

@Test func aRecordBodyThatDecodesPastTheBoundIsABadResponseNotAnOversizedRecord() async throws {
    let socket = ControlRelay(), relay = controlFixture(socket), events = try await relay.connect()
    await socket.seed(kind: "keywrap", id: "a", body: Data(repeating: 0xA5, count: RelayBridge.maximumRecordBody + 1))
    #expect(try await relay.recordGet(kind: "keywrap", id: "a") == AccountRecordResult(error: "bad-response", version: 0, body: nil))
    await socket.seed(kind: "keywrap", id: "b", body: Data(repeating: 0xA5, count: RelayBridge.maximumRecordBody))
    #expect(try await relay.recordGet(kind: "keywrap", id: "b").body?.count == RelayBridge.maximumRecordBody)
    #expect(await socket.closed == false)
    withExtendedLifetime(events) {}
    await relay.disconnect()
}

@Test func aSuccessfulRecordResultWithoutItsVersionOrBodyIsABadResponseNotAMissingRecord() async throws {
    let socket = ControlRelay(), relay = controlFixture(socket), events = try await relay.connect()
    await socket.setBareResults()
    let bad = AccountRecordResult(error: "bad-response", version: 0, body: nil)
    #expect(try await relay.recordGet(kind: "manifest", id: "p1") == bad)
    #expect(try await relay.recordPut(kind: "manifest", id: "p1", expectedVersion: 0, body: Data("one".utf8)) == bad)
    #expect(await socket.closed == false)
    withExtendedLifetime(events) {}
    await relay.disconnect()
}

@Test func aRecordResultOfTheWrongTypeIsIgnoredAndAPendingRecordFailsWhenTheRelayEnds() async throws {
    let socket = ControlRelay(behavior: .wrongType), relay = controlFixture(socket), events = try await relay.connect()
    let request = Task { try await relay.recordGet(kind: "manifest", id: "p1") }
    for _ in 0 ..< 200 { if await socket.texts.isEmpty { try await Task.sleep(for: .milliseconds(5)) } }
    try await Task.sleep(for: .milliseconds(50))
    #expect(await socket.closed == false)
    await relay.disconnect()
    await #expect(throws: RelayError.disconnected) { try await request.value }
    withExtendedLifetime(events) {}
}
