@testable import AgentBridgeClientState
import Foundation
import Testing

private func frame(_ body: String, id: String = "r-1", sender: String = "owner:me", length: Int? = nil) -> String {
    "[ab:from=\(sender)|id=\(id)|seq=u1|at=2026-12-12T16:55:51-08:00|pri=urgent|n=\(length ?? body.utf16.count)] \(body)"
}

@Test func deliveryEnvelopeDisplayRemovesOnlyFormattedHeadersAndSeparatesMessages() {
    let first = frame("fix the build", length: 15)
    let second = frame("done", id: "r.2", sender: "agent:a-1 (Builder)")
    let nested = frame("(" + first.dropFirst())
    #expect(DeliveryEnvelopeDisplay.text(first + "  " + second) == "fix the build\n\ndone")
    #expect(DeliveryEnvelopeDisplay.text(first + "\n\n" + second) == "fix the build\n\ndone")
    #expect(DeliveryEnvelopeDisplay.text(nested) == "fix the build")
    #expect(DeliveryEnvelopeDisplay.text("\u{85}" + first + "\u{feff}") == "fix the build\u{feff}")
    #expect(DeliveryEnvelopeDisplay.text("intro " + frame("notice", sender: "system")) == "intro\n\nnotice")
    for words in [" see [ab:from=owner:x] in the log ", first.replacingOccurrences(of: "2026-12-12T16:55:51-08:00", with: "tomorrow")] {
        #expect(DeliveryEnvelopeDisplay.text(words) == words)
    }
}

@Test func deliveryEnvelopeOwnerMessagesUseUTF16LengthsAcrossBatches() {
    let first = UUID(), second = UUID()
    let one = frame("héllo 👍", id: first.uuidString.lowercased(), length: 8)
    let two = frame("done", id: second.uuidString, sender: "owner:a%20b (My Mac)")
    let other = frame("hello", id: UUID().uuidString, sender: "agent:helper")
    for separator in [" ", "  ", "\n\n"] {
        let batch = [one, other, two].joined(separator: separator)
        #expect(DeliveryEnvelopeDisplay.ownerMessages(batch) == [first: "héllo 👍", second: "done"])
    }
    #expect(DeliveryEnvelopeDisplay.ownerMessages(one + " " + String(two.dropLast())) == [first: "héllo 👍"])
}

@Test func deliveryEnvelopeOwnerMessagesRejectDefusedMalformedAndAmbiguousFrames() {
    let id = UUID().uuidString
    let frameText = frame("yes", id: id)
    let bad = [
        "(" + frameText.dropFirst(), "prefix " + frameText, frameText + " extra", frame("no"),
        frame("👍", id: id, length: 1), frame("yes", id: id, length: Int.max),
        frameText.replacingOccurrences(of: "2026-12-12", with: "2026-02-31"),
        frameText.replacingOccurrences(of: "seq=u1", with: "seq=q0"),
        frameText.replacingOccurrences(of: "] ", with: "]"),
        frameText + " " + frameText,
    ]
    for value in bad {
        #expect(DeliveryEnvelopeDisplay.ownerMessages(value).isEmpty)
    }
}

@Test func deliveryEnvelopeNormalizationDefusesMarkersAfterCompatibilityAndWhitespaceCleanup() {
    #expect(DeliveryEnvelopeDisplay.normalized(" \r\n one\t \u{85}two\u{00}\u{200d}   ") == "one two")
    #expect(DeliveryEnvelopeDisplay.normalized("[AB:x] ［ａｂ：from=owner］ [a\u{200d}b:y]") == "(AB:x] (ab:from=owner] (ab:y]")
    #expect(Array(DeliveryEnvelopeDisplay.normalized("e\u{200b}\u{301}").utf8) == Array("é".utf8))
}
