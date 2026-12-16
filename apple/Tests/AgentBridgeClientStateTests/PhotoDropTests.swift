@testable import AgentBridgeClientState
import Foundation
import Testing
import UniformTypeIdentifiers

@MainActor private func photoProvider() -> NSItemProvider {
    let item = NSItemProvider()
    item.registerDataRepresentation(forTypeIdentifier: UTType.png.identifier, visibility: .all) { _ in
        Issue.record("Proposing a drop must never load the image.")
        return nil
    }
    return item
}

@MainActor @Test func photoDropAcceptsOneImageOnlyWithSpaceAndExplicitConsent() throws {
    let provider = photoProvider()
    let connection = UUID()
    func offer(_ items: [NSItemProvider], enabled: Bool = true, count: Int = 9) -> PhotoDrop? {
        PhotoDrop(items, connection: connection, selection: "a", machine: "Mac", enabled: enabled, count: count)
    }
    #expect(offer([]) == nil)
    #expect(offer([NSItemProvider()]) == nil)
    #expect(offer([provider, provider]) == nil)
    #expect(offer([provider], enabled: false) == nil)
    #expect(offer([provider], count: 10) == nil)
    let accepted = try #require(offer([provider]))
    #expect(accepted.confirm(connection: connection, selection: "a", machine: "Mac", enabled: true, count: 9) === provider)
    #expect(accepted.confirm(connection: connection, selection: "a", machine: "Mac", enabled: true, count: 9) == nil)
}

@MainActor @Test func photoDropRejectsCancelledOrStaleDestinationsAtConfirmation() throws {
    let connection = UUID()
    for (id, session, name, enabled, count) in [(UUID(), "a", "Mac", true, 0), (connection, "b", "Mac", true, 0),
                                                (connection, "a", "Other", true, 0), (connection, "a", "Mac", false, 0),
                                                (connection, "a", "Mac", true, 10), (connection, "a", "Mac", true, 0)]
    {
        let offer = try #require(PhotoDrop([photoProvider()], connection: connection, selection: "a", machine: "Mac", enabled: true, count: 0))
        if session == "a", name == "Mac", id == connection, enabled, count == 0 { offer.cancel() }
        #expect(offer.confirm(connection: id, selection: session, machine: name, enabled: enabled, count: count) == nil)
        #expect(offer.confirm(connection: connection, selection: "a", machine: "Mac", enabled: true, count: 0) == nil)
    }
}

@Test func photoDropChecksFileContentsAndRejectsLinksAndRenamedText() throws {
    let directory = try BridgeAttachmentImage.temporaryDirectory()
    defer { try? FileManager.default.removeItem(at: directory) }
    let file = directory.appendingPathComponent("image.png")
    let link = directory.appendingPathComponent("link.png")
    try Data("plain text".utf8).write(to: file)
    #expect(!PhotoDrop.isImageFile(file))
    #expect(!PhotoDrop.isImageFile(directory))
    let png = try #require(Data(base64Encoded: "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="))
    try png.write(to: file)
    #expect(PhotoDrop.isImageFile(file))
    try FileManager.default.createSymbolicLink(at: link, withDestinationURL: file)
    #expect(!PhotoDrop.isImageFile(link))
}
