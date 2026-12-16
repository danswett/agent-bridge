@testable import AgentBridgeClientState
import Testing

@Test func dictationReplacesTentativeWordsAndCommitsOnlyFinalSegments() {
    var transcript = DictationTranscript()
    transcript.receive("Check the graph", isFinal: false)
    transcript.receive("Check the draft.", isFinal: true)
    transcript.receive(" Then file", isFinal: false)
    #expect(transcript.preview == "Check the draft. Then file")
    #expect(transcript.final == "Check the draft.")
    transcript.receive(" Then reply.", isFinal: true)
    #expect(transcript.final == "Check the draft. Then reply.")
}
