import Foundation
import ImageIO
import UniformTypeIdentifiers

/// Hold a provider, not its data, until the person confirms the receiving machine.
@MainActor
final class PhotoDrop {
    private var provider: NSItemProvider?
    private let connection: UUID
    private let selection: String
    let machine: String

    init?(_ providers: [NSItemProvider], connection: UUID, selection: String?, machine: String,
          enabled: Bool, count: Int)
    {
        guard enabled, count < 10, providers.count == 1, let selection,
              let item = providers.first, item.hasItemConformingToTypeIdentifier(UTType.image.identifier)
        else { return nil }
        provider = item
        self.connection = connection
        self.selection = selection
        self.machine = machine
    }

    func cancel() {
        provider = nil
    }

    func confirm(connection: UUID, selection: String?, machine: String, enabled: Bool, count: Int) -> NSItemProvider? {
        defer { cancel() }
        guard enabled, count < 10, connection == self.connection,
              selection == self.selection, machine == self.machine else { return nil }
        return provider
    }

    nonisolated static func isImageFile(_ url: URL) -> Bool {
        guard url.isFileURL,
              let metadata = try? url.resourceValues(forKeys: [.isRegularFileKey, .isSymbolicLinkKey, .fileSizeKey]),
              metadata.isRegularFile == true, metadata.isSymbolicLink == false,
              let size = metadata.fileSize, size > 0, size <= BridgeAttachmentImage.maximumInputBytes,
              let source = CGImageSourceCreateWithURL(url as CFURL, [kCGImageSourceShouldCache: false] as CFDictionary),
              let type = CGImageSourceGetType(source), UTType(type as String)?.conforms(to: .image) == true
        else { return false }
        return CGImageSourceGetCount(source) > 0
    }
}
