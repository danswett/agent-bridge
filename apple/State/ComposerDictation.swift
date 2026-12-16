import AVFoundation
import Observation
import Speech

/// Volatile hypotheses replace one another. Only finalized segments enter the draft.
struct DictationTranscript {
    private(set) var final = ""
    private(set) var preview = ""

    mutating func receive(_ words: String, isFinal: Bool) {
        preview = final + words
        if isFinal { final = preview }
    }
}

#if compiler(>=6.2)
    @available(iOS 26, macOS 26, *)
    @MainActor @Observable
    final class ComposerDictation {
        enum Phase: Equatable {
            case idle, permission, preparing, downloading, listening, finishing
        }

        private(set) var phase = Phase.idle
        private(set) var preview = ""
        var problem: String?
        var active: Bool { phase != .idle }

        // The workbench and separate local windows must never share microphone input.
        private weak static var owner: ComposerDictation?
        private let audio = DictationAudio()
        private var windowActive = true
        private var analyzer: SpeechAnalyzer?
        private var task: Task<Void, Never>?
        private var timeout: Task<Void, Never>?
        private var token: UUID?
        private var receive: ((String) -> Void)?

        func windowActivity(_ active: Bool) {
            windowActive = active
            // The system permission prompt can temporarily deactivate the window.
            if !active, self.active, phase != .permission { cancel() }
        }

        func start(receive: @escaping (String) -> Void) {
            guard !active else { return }
            guard Self.owner == nil else {
                problem = "Finish dictation in the other window first."
                return
            }
            Self.owner = self
            self.receive = receive
            problem = nil
            let id = UUID()
            token = id
            phase = .permission
            #if DEBUG
                if ProcessInfo.processInfo.arguments.contains("--ui-fixture") {
                    if ProcessInfo.processInfo.arguments.contains("--simulated-dictation") {
                        phase = .listening
                        preview = "Check the draft"
                        return
                    }
                    guard Self.permissionCheckOnly else {
                        cancel(problem: "Microphone capture is off in sample sessions.")
                        return
                    }
                }
            #endif
            task = Task { [self] in
                do {
                    guard await Self.microphonePermission() else {
                        throw Failure.permission
                    }
                    try Task.checkCancellation()
                    // Permission completion can arrive while the system alert still
                    // covers this window. Let it close before preparing any input.
                    for _ in 0 ..< 40 {
                        if windowActive { break }
                        try await Task.sleep(for: .milliseconds(50))
                    }
                    guard windowActive else { throw Failure.interrupted }
                    #if DEBUG
                        // Exercise the system prompt in UI tests without opening an input device.
                        if Self.permissionCheckOnly {
                            cancel(problem: "Microphone permission granted.")
                            return
                        }
                    #endif
                    phase = .preparing
                    guard let locale = await DictationTranscriber.supportedLocale(equivalentTo: .current) else {
                        throw Failure.language
                    }
                    try Task.checkCancellation()
                    let transcriber = DictationTranscriber(locale: locale, preset: .progressiveLongDictation)
                    if let request = try await AssetInventory.assetInstallationRequest(supporting: [transcriber]) {
                        try Task.checkCancellation()
                        phase = .downloading
                        try await request.downloadAndInstall()
                    }
                    try Task.checkCancellation()
                    guard let format = await SpeechAnalyzer.bestAvailableAudioFormat(compatibleWith: [transcriber]) else {
                        throw Failure.language
                    }
                    try Task.checkCancellation()
                    let engine = SpeechAnalyzer(modules: [transcriber])
                    analyzer = engine
                    try await engine.prepareToAnalyze(in: format)
                    try Task.checkCancellation()
                    guard windowActive else { cancel(); return }
                    let stream = try audio.start(format: format) { [weak self] in
                        guard let self, token == id else { return }
                        cancel(problem: "Audio input changed or stopped. Try dictating again.")
                    }
                    phase = .listening
                    let message = try await transcribe(stream, with: engine, module: transcriber, id: id)
                    guard token == id else { return }
                    finish(message)
                } catch {
                    guard token == id else { return }
                    if error is AudioInputError {
                        cancel(problem: "Microphone input isn’t ready. Check your audio device and try again.")
                        return
                    }
                    cancel(problem: (error as? Failure)?.message ?? (phase == .downloading
                            ? "Couldn’t download Apple’s dictation language files. Check the connection and try again."
                            : "Dictation couldn’t finish. Check the microphone and dictation language, then try again."))
                }
            }
        }

        #if DEBUG
            private static var permissionCheckOnly: Bool {
                #if targetEnvironment(simulator)
                    ProcessInfo.processInfo.arguments.contains("--dictation-permission-check")
                #else
                    false
                #endif
            }
        #endif

        private static func microphonePermission() async -> Bool {
            #if os(iOS)
                switch AVAudioApplication.shared.recordPermission {
                case .granted: true
                case .undetermined: await AVAudioApplication.requestRecordPermission()
                default: false
                }
            #else
                await AVCaptureDevice.requestAccess(for: .audio)
            #endif
        }

        func stop() {
            guard phase == .listening else { return }
            phase = .finishing
            audio.stop()
            #if DEBUG
                if analyzer == nil { finish(preview); return }
            #endif
            timeout = Task {
                try? await Task.sleep(for: .seconds(10))
                guard !Task.isCancelled, phase == .finishing else { return }
                cancel(problem: "Dictation timed out. Try again.")
            }
        }

        func cancel(problem: String? = nil) {
            task?.cancel()
            audio.stop()
            if let analyzer { Task { await analyzer.cancelAndFinishNow() } }
            reset()
            self.problem = problem
        }

        private func reset() {
            if Self.owner === self { Self.owner = nil }
            timeout?.cancel()
            timeout = nil
            task = nil
            token = nil
            receive = nil
            analyzer = nil
            preview = ""
            phase = .idle
        }

        private func finish(_ words: String) {
            let apply = receive
            reset()
            if words.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                problem = "No speech detected. Try again."
            } else {
                apply?(words)
            }
        }

        private func transcribe(_ stream: AsyncStream<AnalyzerInput>, with engine: SpeechAnalyzer,
                                module: DictationTranscriber, id: UUID) async throws -> String
        {
            let results = Task {
                var transcript = DictationTranscript()
                do {
                    for try await result in module.results {
                        try Task.checkCancellation()
                        guard token == id else { throw CancellationError() }
                        transcript.receive(String(result.text.characters), isFinal: result.isFinal)
                        preview = transcript.preview
                    }
                } catch {
                    if token == id { audio.stop() }
                    throw error
                }
                return transcript.final
            }
            defer { results.cancel() }
            guard let end = try await engine.analyzeSequence(stream) else { throw Failure.noAudio }
            try Task.checkCancellation()
            guard phase == .finishing else { throw Failure.interrupted }
            try await engine.finalizeAndFinish(through: end)
            return try await results.value
        }

        private enum Failure: Error {
            case permission, language, noAudio, interrupted

            var message: String {
                switch self {
                case .permission: "Allow microphone access for Slipgates in Settings → Privacy & Security → Microphone."
                case .language: "Apple dictation isn’t available for the current language on this device."
                case .noAudio: "No audio was captured. Check the microphone and try again."
                case .interrupted: "Dictation was interrupted. Try again."
                }
            }
        }
    }
#endif
