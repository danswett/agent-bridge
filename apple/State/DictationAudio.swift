#if compiler(>=6.2)
    import AVFoundation
    import Speech
    #if os(macOS)
        import CoreAudio
    #endif

    enum AudioInputError: Error { case unavailable, conversion }

    /// One converter per tap keeps the sample-rate filter continuous across buffers.
    nonisolated struct DictationPCM: Sendable {
        private let source: AVAudioFormat
        private let converter: AVAudioConverter?

        init(from source: AVAudioFormat, to target: AVAudioFormat) throws {
            guard source.channelCount > 0, source.sampleRate.isFinite, source.sampleRate > 0,
                  target.channelCount > 0, target.sampleRate.isFinite, target.sampleRate > 0
            else {
                throw AudioInputError.unavailable
            }
            self.source = source
            if source == target {
                converter = nil
            } else {
                guard let converter = AVAudioConverter(from: source, to: target) else { throw AudioInputError.conversion }
                converter.primeMethod = .none
                self.converter = converter
            }
        }

        func convert(_ buffer: AVAudioPCMBuffer) throws -> AVAudioPCMBuffer? {
            guard buffer.format == source else { throw AudioInputError.conversion }
            guard buffer.frameLength > 0 else { return nil }
            guard let converter else {
                // The engine can reuse tap storage before the analyzer consumes it.
                guard let copy = buffer.mutableCopy() as? AVAudioPCMBuffer else { throw AudioInputError.conversion }
                return copy
            }
            let format = converter.outputFormat
            let frames = ceil(Double(buffer.frameLength) * format.sampleRate / source.sampleRate)
            guard let capacity = AVAudioFrameCount(exactly: frames),
                  let output = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: capacity) else { throw AudioInputError.conversion }
            var supplied = false
            var error: NSError?
            let status = converter.convert(to: output, error: &error) { _, state in
                // A second pull must wait for the next tap, never replay these frames.
                guard !supplied else { state.pointee = .noDataNow; return nil }
                supplied = true
                state.pointee = .haveData
                return buffer
            }
            guard error == nil, status == .haveData || status == .inputRanDry else { throw AudioInputError.conversion }
            return output.frameLength > 0 ? output : nil
        }
    }

    @available(iOS 26, macOS 26, *)
    @MainActor
    final class DictationAudio {
        private var engine: AVAudioEngine?
        private var continuation: AsyncStream<AnalyzerInput>.Continuation?
        private var observers: [NSObjectProtocol] = []
        private var generation: UUID?
        #if os(iOS)
            private var active = false
        #elseif os(macOS)
            private var inputDevice = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyDefaultInputDevice,
                                                                 mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
            private var listener: AudioObjectPropertyListenerBlock?
        #endif

        /// On OS 26 installing a tap on an unconfigured input node can raise an
        /// Objective-C exception. Reject empty or changing formats before that call.
        nonisolated static func tapFrames(hardwareRate: Double, channels: AVAudioChannelCount, outputRate: Double) throws -> AVAudioFrameCount {
            guard channels > 0, hardwareRate.isFinite, hardwareRate > 0, outputRate == hardwareRate,
                  let frames = AVAudioFrameCount(exactly: ceil(outputRate / 10)), frames > 0
            else {
                throw AudioInputError.unavailable
            }
            return frames
        }

        func start(format: AVAudioFormat, onFailure: @escaping @MainActor @Sendable () -> Void) throws -> AsyncStream<AnalyzerInput> {
            guard generation == nil else { throw AudioInputError.unavailable }
            let token = UUID()
            generation = token
            // Configuration notifications can arrive on an engine queue. Defer
            // teardown, and ignore delayed events from an earlier recording.
            let fail: @Sendable () -> Void = { [weak self] in
                Task { @MainActor in
                    guard let self, self.generation == token else { return }
                    self.stop()
                    onFailure()
                }
            }
            do {
                #if os(iOS)
                    guard AVAudioApplication.shared.recordPermission == .granted else { throw AudioInputError.unavailable }
                    let session = AVAudioSession.sharedInstance()
                    try session.setCategory(.record, mode: .measurement)
                    try session.setActive(true)
                    active = true
                    let inputs = session.currentRoute.inputs.map(\.uid)
                    let rate = session.sampleRate
                    guard session.isInputAvailable, !inputs.isEmpty, session.inputNumberOfChannels > 0,
                          rate.isFinite, rate > 0 else { throw AudioInputError.unavailable }
                    for name in [AVAudioSession.interruptionNotification, AVAudioSession.mediaServicesWereLostNotification,
                                 AVAudioSession.mediaServicesWereResetNotification]
                    {
                        observers.append(NotificationCenter.default.addObserver(forName: name, object: session, queue: nil) { _ in fail() })
                    }
                    observers.append(NotificationCenter.default.addObserver(forName: AVAudioSession.routeChangeNotification, object: session, queue: nil) { _ in
                        let current = AVAudioSession.sharedInstance()
                        if current.currentRoute.inputs.map(\.uid) != inputs || current.sampleRate != rate { fail() }
                    })
                #elseif os(macOS)
                    guard AVCaptureDevice.default(for: .audio) != nil else { throw AudioInputError.unavailable }
                    // Two different microphones can have identical engine formats.
                    let changed: AudioObjectPropertyListenerBlock = { @Sendable _, _ in fail() }
                    guard AudioObjectAddPropertyListenerBlock(AudioObjectID(kAudioObjectSystemObject), &inputDevice, .main, changed) == noErr else {
                        throw AudioInputError.unavailable
                    }
                    listener = changed
                #endif
                let engine = AVAudioEngine()
                let input = engine.inputNode
                let hardware = input.inputFormat(forBus: 0)
                guard hardware.channelCount > 0, hardware.sampleRate.isFinite, hardware.sampleRate > 0 else { throw AudioInputError.unavailable }
                let source = input.outputFormat(forBus: 0)
                let frames = try Self.tapFrames(hardwareRate: hardware.sampleRate, channels: source.channelCount, outputRate: source.sampleRate)
                let pcm = try DictationPCM(from: source, to: format)
                observers.append(NotificationCenter.default.addObserver(forName: .AVAudioEngineConfigurationChange,
                                                                        object: engine, queue: nil) { _ in fail() })
                let (stream, continuation) = AsyncStream<AnalyzerInput>.makeStream(bufferingPolicy: .bufferingOldest(12))
                self.continuation = continuation
                #if os(iOS)
                    guard session.currentRoute.inputs.map(\.uid) == inputs, session.inputNumberOfChannels > 0,
                          session.sampleRate == rate, rate == hardware.sampleRate else { throw AudioInputError.unavailable }
                #endif
                try Self.installTap(input, frames: frames) { buffer in
                    do {
                        guard let output = try pcm.convert(buffer) else { return }
                        if case .dropped = continuation.yield(AnalyzerInput(buffer: output)) { fail() }
                    } catch { fail() }
                }
                self.engine = engine
                engine.prepare()
                try engine.start()
                return stream
            } catch {
                stop()
                throw error
            }
        }

        /// A legacy tap callback inherits actor isolation at its creation site.
        /// Keep it off the main actor on every SDK.
        private nonisolated static func installTap(_ node: AVAudioInputNode, frames: AVAudioFrameCount,
                                                   receive: @escaping @Sendable (AVAudioPCMBuffer) -> Void) throws
        {
            #if compiler(>=6.4)
                if #available(iOS 27, macOS 27, *) {
                    try node.installAudioTap(onBus: 0, bufferSize: frames, format: nil) { buffer, _ in
                        receive(AVAudioPCMBuffer(copying: buffer))
                    }
                    return
                }
            #endif
            node.installTap(onBus: 0, bufferSize: frames, format: nil) { buffer, _ in receive(buffer) }
        }

        func stop() {
            generation = nil
            for observer in observers { NotificationCenter.default.removeObserver(observer) }
            observers.removeAll()
            #if os(macOS)
                if let listener {
                    AudioObjectRemovePropertyListenerBlock(AudioObjectID(kAudioObjectSystemObject), &inputDevice, .main, listener)
                    self.listener = nil
                }
            #endif
            engine?.stop()
            engine?.inputNode.removeTap(onBus: 0)
            engine = nil
            continuation?.finish()
            continuation = nil
            #if os(iOS)
                if active {
                    try? AVAudioSession.sharedInstance().setActive(false, options: .notifyOthersOnDeactivation)
                    active = false
                }
            #endif
        }

        isolated deinit { stop() }
    }
#endif
