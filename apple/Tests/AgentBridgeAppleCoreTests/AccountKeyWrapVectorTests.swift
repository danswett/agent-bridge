@testable import AgentBridgeAppleCore
import CryptoKit
import Foundation
import Testing

/// docs/protocol/vectors/account-key.json's wrap and refusedContexts sections (session-list-sync.md §7), opened
/// as pwa/test/unit/account-key.test.mjs opens them: with the public test scalar 2, never a product key.
private struct WrapVectors {
    let context: AccountKeyWrapContext
    let key: Data
    let commitment: Data
    let wrap: [String: String]
    let refused: [[String: String]]
    let recipient: NoiseKeyPair

    init() throws {
        var url = URL(fileURLWithPath: #filePath)
        for _ in 0 ..< 4 {
            url.deleteLastPathComponent()
        }
        let data = try Data(contentsOf: url.appendingPathComponent("docs/protocol/vectors/account-key.json"))
        let root = try #require(JSONSerialization.jsonObject(with: data) as? [String: Any])
        let c = try #require(root["context"] as? [String: String])
        let key = try AccountKeyContext(account: #require(c["account"]), generation: #require(c["generation"]),
                                        epoch: #require(c["epoch"]))
        context = try AccountKeyWrapContext(key: key, recipient: #require(c["recipient"]), add: #require(c["add"]),
                                            manifestHash: #require(c["manifestHash"]))
        self.key = try RelayWire.unhex(#require(c["key"]))
        let manifest = try #require((root["manifest"] as? [String: Any])?["body"] as? String)
        let body = try #require(JSONSerialization.jsonObject(with: Data(manifest.utf8)) as? [String: Any])
        let text = try #require(body["commitment"] as? String)
        commitment = try #require(BridgeBase64URL.decode(text))
        wrap = try #require(root["wrap"] as? [String: String])
        refused = try #require(root["refusedContexts"] as? [[String: String]])
        recipient = try NoiseKeyPair(rawRepresentation: Data(repeating: 0, count: 31) + [2])
    }

    func bytes(_ name: String) throws -> Data {
        try RelayWire.unhex(#require(wrap[name]))
    }

    func open(_ sealed: Data, _ context: AccountKeyWrapContext? = nil) throws -> Data {
        try AccountKey.unwrap(device: recipient, context: context ?? self.context, sealed: sealed, expectedCommitment: commitment)
    }

    /// The refusal code opening `sealed` gives, or nil if it opens.
    func refusal(_ sealed: Data, _ context: AccountKeyWrapContext? = nil) -> String? {
        do {
            _ = try open(sealed, context)
            return nil
        } catch {
            return (error as? AccountKeyFailure)?.code ?? "\(error)"
        }
    }
}

@Test func accountKeyWrapVectorDerivesItsKekAndOpensToTheCommittedKey() throws {
    let v = try WrapVectors()
    let (shared, salt, info, kekBytes) = try (v.bytes("shared"), v.bytes("salt"), v.bytes("info"), v.bytes("kek"))
    let (header, sealed, aad) = try (v.bytes("header"), v.bytes("sealed"), v.bytes("aad"))
    #expect(v.recipient.deviceID == v.context.recipient)
    let kek = HKDF<SHA256>.deriveKey(inputKeyMaterial: SymmetricKey(data: shared), salt: salt, info: info, outputByteCount: 32)
    #expect(kek.withUnsafeBytes { (raw: UnsafeRawBufferPointer) in Data(raw) } == kekBytes)
    #expect(sealed.count == AccountKey.wrapSize && Data(sealed.prefix(header.count)) == header)
    let nonce = try AES.GCM.Nonce(data: Data(header.suffix(12)))
    let box = try AES.GCM.SealedBox(nonce: nonce, ciphertext: Data(sealed.dropFirst(115).prefix(32)), tag: Data(sealed.suffix(16)))
    let opened = try AES.GCM.open(box, using: kek, authenticating: aad)
    #expect(opened == v.key)
    let commitment = try AccountKey.keyCommitment(epochKey: v.key, context: v.context.key)
    #expect(commitment == v.commitment)
    let unwrapped = try v.open(sealed)
    #expect(unwrapped == v.key)
}

@Test func accountKeyWrapVectorRefusesEveryContextChangeCorruptionAndLength() throws {
    let v = try WrapVectors()
    let (header, sealed, aad, kekBytes) = try (v.bytes("header"), v.bytes("sealed"), v.bytes("aad"), v.bytes("kek"))
    for change in v.refused {
        var context = v.context
        context.key.account = change["account"] ?? context.key.account
        context.key.generation = change["generation"] ?? context.key.generation
        context.key.epoch = change["epoch"] ?? context.key.epoch
        context.recipient = change["recipient"] ?? context.recipient
        context.add = change["add"] ?? context.add
        context.manifestHash = change["manifestHash"] ?? context.manifestHash
        let code = change["epoch"] != nil ? "epoch" : change["recipient"] != nil ? "recipient" : "tag"
        #expect(v.refusal(sealed, context) == code, "\(change)")
    }
    let flips = [(0, "format"), (4, "format"), (5, "format"), (6, "epoch"), (22, "recipient"),
                 (38, "point"), (70, "point"), (103, "tag"), (115, "tag"), (162, "tag")]
    for (at, code) in flips {
        var altered = Array(sealed)
        altered[at] ^= 1
        #expect(v.refusal(Data(altered)) == code, "byte \(at)")
    }
    for object in [Data(), Data(sealed.dropLast()), sealed + Data([0])] {
        #expect(v.refusal(object) == "length")
    }
    let nonce = try AES.GCM.Nonce(data: Data(header.suffix(12)))
    let box = try AES.GCM.seal(Data(count: 32), using: SymmetricKey(data: kekBytes), nonce: nonce, authenticating: aad)
    #expect(v.refusal(header + box.ciphertext + box.tag) == "commitment")
}

@Test func accountKeyWrapsAFreshKeyTheVectorRecipientOpens() throws {
    let v = try WrapVectors()
    let vector = try v.bytes("sealed")
    let sealed = try AccountKey.wrap(epochKey: v.key, context: v.context, recipientPoint: v.recipient.publicKey)
    #expect(sealed.count == AccountKey.wrapSize && sealed != vector)
    let unwrapped = try v.open(sealed)
    #expect(unwrapped == v.key)
}
