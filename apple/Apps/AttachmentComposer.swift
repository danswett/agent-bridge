import AgentBridgeAppleCore
import CoreTransferable
import PhotosUI
import SwiftUI
import UniformTypeIdentifiers
#if os(macOS)
    import AppKit
#endif

@MainActor
struct AttachmentComposer: View {
    let store: BridgeStore
    let host: HostStore
    @Binding var attachments: [(UUID, String)]
    var disabled = false
    var onBusy: (Bool) -> Void = { _ in }

    var body: some View {
        InlineAttachments(store: store, host: host, attachments: $attachments, disabled: disabled, onBusy: onBusy, expanded: true) { files, actions in
            VStack(alignment: .leading, spacing: 10) {
                files
                actions
                if host.can("sessions.attach") {
                    Text("Selected files upload to this machine before you send. Choose up to 10 files. Images may be reduced to fit.")
                        .font(.caption).foregroundStyle(.secondary)
                }
            }
        }
    }
}

struct AttachmentChips: View {
    let attachments: [(UUID, String)]
    let thumbnails: [UUID: CGImage]
    let expanded: Bool
    let disabled: Bool
    let progress: String?
    let fraction: Double?
    let error: String?
    let remove: (UUID) -> Void
    let canCancel: Bool
    let cancel: () -> Void

    var body: some View {
        if expanded {
            ForEach(attachments, id: \.0) { file in
                HStack {
                    Label(file.1, systemImage: "paperclip").lineLimit(2)
                    Spacer()
                    removeButton(file)
                }
            }
        } else if !attachments.isEmpty {
            ScrollView(.horizontal) {
                HStack(spacing: 8) {
                    ForEach(attachments, id: \.0) { file in
                        if let thumbnail = thumbnails[file.0] {
                            ZStack(alignment: .topTrailing) {
                                Image(thumbnail, scale: 2, label: Text(verbatim: file.1))
                                    .resizable().scaledToFill()
                                    .frame(width: 86, height: 72)
                                    .background(.quaternary)
                                    .clipShape(.rect(cornerRadius: 12))
                                    .help(Text(verbatim: file.1))
                                removeButton(file, overImage: true)
                            }
                        } else {
                            HStack(spacing: 4) {
                                Label(file.1, systemImage: "paperclip")
                                    .lineLimit(1).truncationMode(.middle).frame(maxWidth: 180)
                                removeButton(file)
                            }
                            .font(.callout)
                            .padding(.leading, 12)
                            .background(.quaternary, in: .capsule)
                        }
                    }
                }
            }
            .scrollIndicators(.hidden)
            .fixedSize(horizontal: false, vertical: true)
        }
        if let progress {
            if let fraction {
                ProgressView(progress, value: fraction)
            } else {
                ProgressView(progress)
            }
            if canCancel {
                Button("Cancel Upload", systemImage: "xmark.circle", action: cancel)
                    .buttonStyle(.borderless)
            }
        }
        if let error {
            Text(error).font(.caption).foregroundStyle(.red)
        }
    }

    private func removeButton(_ file: (UUID, String), overImage: Bool = false) -> some View {
        Button {
            remove(file.0)
        } label: {
            Image(systemName: "xmark.circle.fill")
                .font(.system(size: overImage ? 19 : 15, weight: .medium))
                .foregroundStyle(overImage ? Color.white : Color.secondary, overImage ? Color.black.opacity(0.72) : Color.secondary.opacity(0.15))
                .frame(minWidth: ComposerControls.attachmentTarget, minHeight: ComposerControls.attachmentTarget)
                .contentShape(.rect)
        }
        .buttonStyle(.plain)
        .accessibilityLabel("Remove \(file.1)")
        .accessibilityIdentifier("attachment.remove.\(file.0.uuidString)")
        .disabled(disabled)
    }
}

struct AttachmentMenu: View {
    enum Source {
        case file, photo
        #if os(macOS)
            case clipboard
        #endif
    }

    let expanded: Bool
    let available: Bool
    let disabled: Bool
    let select: (Source) -> Void

    var body: some View {
        if available {
            if expanded {
                HStack { choices }.buttonStyle(.borderless).disabled(disabled)
            } else {
                Menu {
                    Section("Files upload to the session’s machine when selected") { choices }
                } label: {
                    Image(systemName: "plus")
                        .font(.body.weight(.medium))
                        .frame(minWidth: ComposerControls.attachmentTarget, minHeight: ComposerControls.attachmentTarget)
                        .contentShape(.rect)
                }
                .menuIndicator(.hidden)
                .menuStyle(.button)
                .buttonStyle(.plain)
                .accessibilityLabel("Add attachment")
                .help("Add attachment")
                .disabled(disabled)
            }
        }
    }

    @ViewBuilder private var choices: some View {
        Button("Attach File", systemImage: "paperclip") { select(.file) }
        Button("Photo", systemImage: "photo") { select(.photo) }
        #if os(macOS)
            Button("Paste Image", systemImage: "clipboard") { select(.clipboard) }
        #endif
    }
}

@MainActor
struct InlineAttachments<Content: View>: View {
    let store: BridgeStore
    let host: HostStore
    @Binding var attachments: [(UUID, String)]
    var disabled = false
    var onBusy: (Bool) -> Void = { _ in }
    var expanded = false
    @ViewBuilder let content: (AttachmentChips, AttachmentMenu) -> Content

    @State private var uploader = BridgeAttachmentUploader()
    @State private var thumbnails: [UUID: CGImage] = [:]
    @State private var importing = false
    @State private var pickingPhoto = false
    @State private var pickerConnection: UUID?
    @State private var photo: PhotosPickerItem?
    @State private var work: Task<Void, Never>?
    @State private var phase = AttachmentWorkState.idle
    private var busy: Bool { phase.busy }
    @State private var message = ""
    @State private var fraction: Double?
    @State private var error: String?

    var body: some View {
        let files = AttachmentChips(attachments: attachments, thumbnails: thumbnails, expanded: expanded, disabled: disabled || busy || !host.isLive,
                                    progress: busy ? message : nil, fraction: fraction, error: error, remove: remove,
                                    canCancel: phase.canCancel, cancel: cancelUpload)
        let actions = AttachmentMenu(expanded: expanded, available: host.can("sessions.attach"),
                                     disabled: disabled || busy || attachments.count >= 10)
        { source in
            pickerConnection = host.connectionID
            switch source {
            case .file: importing = true
            case .photo: pickingPhoto = true
            #if os(macOS)
                case .clipboard: pasteImage()
            #endif
            }
        }
        content(files, actions)
            .fileImporter(isPresented: $importing, allowedContentTypes: [.item]) { result in
                guard pickerConnection == host.connectionID else { return }
                switch result {
                case let .success(url): start { ImportedAttachment(url: url, temporaryDirectory: nil) }
                case let .failure(failure): error = BridgeShownError.sentence(for: failure)
                }
            }
            .photosPicker(isPresented: $pickingPhoto, selection: $photo, matching: .images)
            .onChange(of: photo) {
                guard let photo else { return }
                self.photo = nil
                guard pickerConnection == host.connectionID else { return }
                start {
                    guard let image = try await photo.loadTransferable(type: ImportedPhoto.self) else { throw BridgeOperationError("The photo could not be imported.") }
                    return ImportedAttachment(url: image.url, temporaryDirectory: image.directory)
                }
            }
            .onChange(of: attachments.map(\.0)) { _, ids in
                thumbnails = thumbnails.filter { ids.contains($0.key) }
            }
            .onChange(of: host.connectionID) {
                pickerConnection = nil
                importing = false
                pickingPhoto = false
                cancelUpload()
                thumbnails = [:]
                attachments = []
                error = nil
            }
            .onDisappear {
                pickerConnection = nil
                cancelUpload()
            }
    }

    private func endpoint(connection: UUID) -> BridgeAttachmentUploadEndpoint {
        BridgeAttachmentUploadEndpoint(capabilities: host.capabilities, isLocal: host.isLocal, validateConnection: { [host] in
            try await MainActor.run {
                guard host.isLive, host.connectionID == connection else { throw BridgeOperationError("The machine connection changed. Attach the file again.") }
            }
        }, send: { [host] operation in
            try await host.call(operation.op, data: operation.data, onlyOn: connection)
        }, uploadBlob: { [store, host] url, type in
            try await store.uploadBlob(url, type: type, to: host, onlyOn: connection)
        })
    }

    private func cancelUpload() {
        if phase.requestCancellation() {
            message = "Cancelling upload…"
            fraction = nil
            work?.cancel()
        }
    }

    private func finish() {
        phase = .idle
        work = nil
        onBusy(false)
    }

    private func start(_ source: @escaping @Sendable () async throws -> ImportedAttachment) {
        guard !busy, !disabled, host.can("sessions.attach"), attachments.count < 10 else { return }
        let connection = host.connectionID
        let endpoint = endpoint(connection: connection)
        let count = attachments.count
        phase = .uploading
        onBusy(true)
        message = "Importing file…"
        fraction = nil
        error = nil
        work = Task {
            defer { finish() }
            do {
                try Task.checkCancellation()
                let imported = try await source()
                defer { imported.removeTemporaryFile() }
                try Task.checkCancellation()
                let file = try await uploader.upload(file: imported.url, existingCount: count, endpoint: endpoint) { update in
                    await MainActor.run {
                        if phase.canCancel {
                            message = update.message
                            fraction = update.fraction
                        }
                    }
                }
                do {
                    try Task.checkCancellation()
                    guard host.connectionID == connection else { throw BridgeOperationError("The machine connection changed. Attach the file again.") }
                    if !expanded { thumbnails[file.id] = file.thumbnail }
                    attachments.append((file.id, file.name + (file.resized ? " (resized)" : "")))
                } catch {
                    // The view can disappear after upload completion but before taking
                    // ownership of the staged ID. Do not leave that file behind.
                    try? await Task { try await uploader.discard(id: file.id, endpoint: endpoint) }.value
                    throw error
                }
            } catch is CancellationError {
                error = nil
            } catch {
                if !Task.isCancelled {
                    self.error = BridgeShownError.sentence(for: error)
                }
            }
        }
    }

    private func remove(_ id: UUID) {
        guard !busy, !disabled else { return }
        let endpoint = endpoint(connection: host.connectionID)
        message = "Removing attachment…"
        fraction = nil
        error = nil
        phase = .removing
        onBusy(true)
        work = Task {
            defer { finish() }
            do {
                try await uploader.discard(id: id, endpoint: endpoint)
                attachments.removeAll { $0.0 == id }
            } catch { self.error = BridgeShownError.sentence(for: error) }
        }
    }

    #if os(macOS)
        private func pasteImage() {
            guard !busy, !disabled else { return }
            let types: [(NSPasteboard.PasteboardType, String)] = [(.png, "png"), (.init("public.jpeg"), "jpg"), (.tiff, "tiff")]
            do {
                guard let image = types.lazy.compactMap({ type, ext in NSPasteboard.general.data(forType: type).map { ($0, ext) } }).first else {
                    throw BridgeOperationError("The clipboard does not contain an image.")
                }
                guard !image.0.isEmpty, image.0.count <= BridgeAttachmentImage.maximumInputBytes else { throw BridgeOperationError("The clipboard image exceeds 100 MiB.") }
                start { try await ClipboardImageImport.shared.write(image.0, extension: image.1) }
            } catch { self.error = BridgeShownError.sentence(for: error) }
        }
    #endif
}

/// Pasteboard access stays on the UI actor; writing up to 100 MiB must not.
private actor ClipboardImageImport {
    static let shared = ClipboardImageImport()

    func write(_ data: Data, extension ext: String) throws -> ImportedAttachment {
        try Task.checkCancellation()
        let directory = try BridgeAttachmentImage.temporaryDirectory()
        let url = directory.appendingPathComponent("image." + ext)
        do {
            try data.write(to: url, options: .atomic)
            try Task.checkCancellation()
            return ImportedAttachment(url: url, temporaryDirectory: directory)
        } catch {
            try? FileManager.default.removeItem(at: directory)
            throw error
        }
    }
}

private struct ImportedAttachment: Sendable {
    let url: URL
    let temporaryDirectory: URL?
    func removeTemporaryFile() {
        if let temporaryDirectory {
            try? FileManager.default.removeItem(at: temporaryDirectory)
        }
    }
}

private struct ImportedPhoto: Transferable, Sendable {
    let url: URL
    let directory: URL

    static var transferRepresentation: some TransferRepresentation {
        FileRepresentation(importedContentType: .image) { received in
            let size = try received.file.resourceValues(forKeys: [.fileSizeKey]).fileSize ?? 0
            guard size > 0, size <= BridgeAttachmentImage.maximumInputBytes else { throw BridgeOperationError("The photo exceeds 100 MiB.") }
            let directory = try BridgeAttachmentImage.temporaryDirectory()
            let file = directory.appendingPathComponent("image" + (received.file.pathExtension.isEmpty ? "" : "." + received.file.pathExtension))
            do { try FileManager.default.copyItem(at: received.file, to: file) }
            catch { try? FileManager.default.removeItem(at: directory); throw error }
            return ImportedPhoto(url: file, directory: directory)
        }
    }
}
