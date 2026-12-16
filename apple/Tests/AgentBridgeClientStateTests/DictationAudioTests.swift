#if compiler(>=6.2)
    @testable import AgentBridgeClientState
    import AVFoundation
    import Testing

    @available(iOS 26, macOS 26, *)
    @Test func dictationDeclinesUnusableOrChangingMicrophoneFormatsBeforeInstallingATap() throws {
        for rate: Double in [0, -1, .nan, .infinity, .greatestFiniteMagnitude] {
            #expect(throws: AudioInputError.unavailable) {
                try DictationAudio.tapFrames(hardwareRate: rate, channels: 1, outputRate: rate)
            }
        }
        #expect(throws: AudioInputError.unavailable) {
            try DictationAudio.tapFrames(hardwareRate: 48000, channels: 0, outputRate: 48000)
        }
        #expect(throws: AudioInputError.unavailable) {
            try DictationAudio.tapFrames(hardwareRate: 48000, channels: 1, outputRate: 44100)
        }
        #expect(try DictationAudio.tapFrames(hardwareRate: 44100, channels: 1, outputRate: 44100) == 4410)
        #expect(try DictationAudio.tapFrames(hardwareRate: 48000, channels: 2, outputRate: 48000) == 4800)
    }

    @Test func dictationConvertsConsecutiveStereoBuffersToSpeechRateMono() throws {
        let source = try #require(AVAudioFormat(standardFormatWithSampleRate: 48000, channels: 2))
        let target = try #require(AVAudioFormat(commonFormat: .pcmFormatInt16, sampleRate: 16000, channels: 1, interleaved: false))
        let converter = try DictationPCM(from: source, to: target)
        let input = try #require(AVAudioPCMBuffer(pcmFormat: source, frameCapacity: 4800))
        input.frameLength = input.frameCapacity
        let channels = try #require(input.floatChannelData)
        for amplitude: Float in [0.25, -0.25] {
            for channel in 0 ..< 2 {
                channels[channel].update(repeating: amplitude, count: Int(input.frameLength))
            }
            let output = try #require(try converter.convert(input))
            #expect(output.format == target)
            #expect(output.frameLength == 1600)
            let samples = try #require(output.int16ChannelData)
            let middle = samples[0][Int(output.frameLength / 2)]
            #expect(Float(middle) * amplitude > 0)
        }
    }

    @Test func dictationPreservesSamplesAfterTheTapReusesAnAlreadyCompatibleBuffer() throws {
        let format = try #require(AVAudioFormat(standardFormatWithSampleRate: 16000, channels: 1))
        let converter = try DictationPCM(from: format, to: format)
        let input = try #require(AVAudioPCMBuffer(pcmFormat: format, frameCapacity: 1))
        #expect(try converter.convert(input) == nil)
        input.frameLength = 1
        let samples = try #require(input.floatChannelData)
        samples[0][0] = 0.5
        let snapshot = try #require(try converter.convert(input))
        samples[0][0] = 0
        #expect(snapshot.floatChannelData?[0][0] == 0.5)
    }

    @Test func dictationRejectsAnUnexpectedMicrophoneFormatChange() throws {
        let source = try #require(AVAudioFormat(standardFormatWithSampleRate: 48000, channels: 1))
        let changed = try #require(AVAudioFormat(standardFormatWithSampleRate: 44100, channels: 1))
        let converter = try DictationPCM(from: source, to: source)
        let input = try #require(AVAudioPCMBuffer(pcmFormat: changed, frameCapacity: 1))
        input.frameLength = 1
        #expect(throws: (any Error).self) { try converter.convert(input) }
    }
#endif
