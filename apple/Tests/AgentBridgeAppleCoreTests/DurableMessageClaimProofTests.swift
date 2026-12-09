@testable import AgentBridgeAppleCore
import CryptoKit
import Foundation
import Testing

// Claim-signing v2 crypto (#5118, docs/design/durable-message-claim-bytes.md, slice 6): Swift signs,
// verifies and proves over the shared fixture's authenticated claim as .NET and the PWA do. Every
// published artifact verifies here, and a Swift signature is the same strict low-S DER.

private typealias Proof = DurableMessageClaimProof
private typealias Codec = DurableMessageClaimBytes

private func auth() throws -> [String: Any] {
    try #require(fixture()["authenticated"] as? [String: Any])
}

private func bytes(_ value: Any?) throws -> Data {
    try RelayWire.unhex(#require(value as? String))
}

private func key(_ name: String, _ field: String) throws -> Data {
    let keys = try #require(auth()["keys"] as? [String: Any])
    return try bytes((keys[name] as? [String: Any])?[field])
}

private func pair(_ name: String) throws -> NoiseKeyPair {
    try NoiseKeyPair(rawRepresentation: key(name, "d"))
}

private func point(_ name: String) throws -> Data {
    try key(name, "public")
}

private func signer() throws -> P256.Signing.PrivateKey {
    try P256.Signing.PrivateKey(rawRepresentation: key("signer", "d"))
}

private func authClaim() throws -> Codec.Claim {
    try claim(auth()["claim"])
}

private func flipped(_ data: Data, at index: Int) -> Data {
    var out = [UInt8](data)
    out[index] ^= 1
    return Data(out)
}

@Test func theNonceHkdfInfoAndFrameAreThePublishedOnes() throws {
    let a = try auth()
    let input = try Proof.proofInput(authClaim())
    #expect(try input.frame == bytes(a["frame"]))
    #expect(try input.nonce == bytes(a["frameSha256"]))
    #expect(try input.info == bytes(a["hkdfInfo"]))
    #expect(Proof.deviceProofDomain == a["deviceProofDomain"] as? String)
}

@Test func theDeviceProofKeepsTheSharedSecretsLeadingZeroAndMatchesFromBothEnds() throws {
    let a = try auth()
    let shared = try pair("sender").sharedSecret(with: point("target"))
    #expect(try shared == bytes(a["sharedSecret"]))
    #expect(shared.count == 32 && shared.first == 0)
    let input = try Proof.proofInput(authClaim())
    let hkdf = HKDF<SHA256>.deriveKey(inputKeyMaterial: SymmetricKey(data: shared), salt: input.nonce, info: input.info, outputByteCount: 32)
    #expect(try hkdf.withUnsafeBytes { Data($0) } == bytes(a["hkdfKey"]))
    let proof = try bytes(a["proof"])
    #expect(try Proof.deviceProof(local: pair("sender"), peer: point("target"), claim: authClaim()) == proof)
    #expect(try Proof.deviceProof(local: pair("target"), peer: point("sender"), claim: authClaim()) == proof)
    #expect(try Proof.verifyDeviceProof(local: pair("target"), peer: point("sender"), claim: authClaim(), proof: proof))
}

@Test func aDeviceProofIsRefusedForAChangedProofClaimAccountOrKey() throws {
    let proof = try bytes(auth()["proof"])
    let target = try pair("target")
    func verify(_ candidate: Data, peer: String = "sender", _ change: (inout Codec.Claim) -> Void = { _ in }) throws -> Bool {
        var c = try authClaim()
        change(&c)
        return try Proof.verifyDeviceProof(local: target, peer: point(peer), claim: c, proof: candidate)
    }
    #expect(try verify(proof))
    #expect(try !verify(flipped(proof, at: 31)))
    #expect(try !verify(proof.prefix(31)))
    #expect(try !verify(proof + [0]))
    #expect(try !verify(proof, peer: "signer"))
    #expect(try !verify(proof) { $0.binding.account = "8" })
    #expect(try !verify(proof) { $0.binding.targetSession = "other-session" })
    #expect(try !verify(proof) { $0.dataSha256 = BridgeBase64URL.encode(Data(count: 32)) })
    let offCurve = try flipped(point("sender"), at: 64)
    #expect(throws: NoiseFailure.invalidPublicKey) {
        try Proof.verifyDeviceProof(local: target, peer: offCurve, claim: authClaim(), proof: proof)
    }
}

@Test func everyPublishedArtifactIsStrictLowSDerThatVerifiesUnderTheSignerKey() throws {
    let artifacts = try #require(auth()["artifacts"] as? [[String: Any]])
    let producers = artifacts.compactMap { $0["producer"] as? String }
    #expect(producers.contains { $0.hasPrefix(".NET") })
    #expect(producers.contains { $0.hasPrefix("JavaScript") })
    for artifact in artifacts {
        let producer = artifact["producer"] as? String ?? "?"
        #expect(artifact["signingVersion"] as? Int == Codec.signingVersion, "\(producer)")
        let signature = try bytes(artifact["signature"])
        let rs = try #require(Proof.strictDER(signature), "\(producer)")
        #expect(!Proof.halfOrder.lexicographicallyPrecedes(rs.s), "\(producer)")
        #expect(try Proof.verifySignature(signature, of: authClaim(), signingPublic: point("signer")), "\(producer)")
        #expect(try !Proof.verifySignature(signature, of: authClaim(), signingPublic: point("sender")), "\(producer)")
    }
}

@Test func aSwiftSignatureIsLowSDerOverTheFrameAndFailsForAnotherClaim() throws {
    let key = try signer()
    for _ in 0 ..< 8 {
        let signature = try Proof.sign(authClaim(), with: key)
        let rs = try #require(Proof.strictDER(signature))
        #expect(Proof.der(rs.r, rs.s) == signature)
        #expect(!Proof.halfOrder.lexicographicallyPrecedes(rs.s))
        #expect(try Proof.verifySignature(signature, of: authClaim(), signingPublic: point("signer")))
        var other = try authClaim()
        other.binding.request = "00112233-4455-6677-8899-aabbccddeef0"
        #expect(try !Proof.verifySignature(signature, of: other, signingPublic: point("signer")))
    }
    var changed = try authClaim()
    changed.action = "session.send"
    let refused = changed
    #expect(throws: Codec.Refusal.action) { try Proof.sign(refused, with: key) }
    #expect(throws: Codec.Refusal.action) { try Proof.verifySignature(Data(), of: refused, signingPublic: point("signer")) }
    // A CryptoKit-produced artifact for the shared fixture's artifacts list, from the Apple CI log.
    let artifact = try Proof.sign(authClaim(), with: key)
    print("Swift CryptoKit claim signature: \(RelayWire.hex(artifact))")
}

@Test func rawRAndSConvertToMinimalLowSDerAndEveryOtherSpellingIsRefused() throws {
    let artifacts = try #require(auth()["artifacts"] as? [[String: Any]])
    let signature = try bytes(artifacts.first?["signature"])
    let rs = try #require(Proof.strictDER(signature))
    let highS = Proof.subtract(Proof.order, rs.s)
    #expect(Proof.fromRaw(Data(rs.r + rs.s)) == signature)
    #expect(Proof.fromRaw(Data(rs.r + highS)) == signature)
    // The same claim under the v1 admission domain: a valid ECDSA signature over another frame.
    var v1 = try [UInt8](Codec.encode(authClaim()))
    v1[44] = UInt8(ascii: "1")
    let refused: [Data] = try [
        Proof.der(rs.r, highS),
        Data(rs.r + rs.s),
        signature + [0],
        Data([0x30, signature[1] + 1, 2, signature[3] + 1, 0]) + signature.dropFirst(4),
        flipped(signature, at: signature.count - 1),
        Data(),
        Proof.fromRaw(signer().signature(for: Data(v1)).rawRepresentation),
    ]
    let signerPoint = try point("signer")
    for bad in refused {
        #expect(try !Proof.verifySignature(bad, of: authClaim(), signingPublic: signerPoint), "\(RelayWire.hex(bad))")
    }
    #expect(try !Proof.verifySignature(signature, of: authClaim(), signingPublic: flipped(signerPoint, at: 64)))
    #expect(try !Proof.verifySignature(signature, of: authClaim(), signingPublic: signerPoint.dropFirst()))
}
