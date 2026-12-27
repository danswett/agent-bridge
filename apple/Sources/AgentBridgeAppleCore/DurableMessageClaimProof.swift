import CryptoKit
import Foundation

/// Claim-signing v2 crypto (#5118, docs/design/durable-message-claim-bytes.md, "What is
/// authenticated"): Swift's side of what .NET's DurableMessageAdmission and the PWA's
/// durable-message-claim-proof.js sign and prove. ECDSA P-256/SHA-256 over the whole canonical
/// frame as strict minimal low-S DER, and a device proof keyed by HKDF over the full 32-byte ECDH
/// x-coordinate. Pure and unwired: nothing sends these yet. Codec refusals pass through unchanged.
public enum DurableMessageClaimProof {
    public static let deviceProofDomain = "agent-bridge durable message device proof v2"

    /// P-256's group order n and n / 2, big-endian.
    static let order = try! [UInt8](RelayWire.unhex("ffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551"))
    static let halfOrder = try! [UInt8](RelayWire.unhex("7fffffff800000007fffffffffffffffde737d56d38bcf4279dce5617e3192a8"))

    /// The frame, its SHA-256 (the proof's salt and nonce), the HKDF info and the account.
    public struct Input: Sendable {
        public let frame: Data
        public let nonce: Data
        public let info: Data
        public let account: String
    }

    public static func proofInput(_ claim: DurableMessageClaimBytes.Claim) throws -> Input {
        let frame = try DurableMessageClaimBytes.encode(claim)
        let b = claim.binding
        let info = [deviceProofDomain, b.account, b.senderHost, b.targetHost].reduce(into: Data()) { out, part in
            let bytes = Data(part.utf8)
            out += withUnsafeBytes(of: UInt32(bytes.count).bigEndian) { Data($0) } + bytes
        }
        return Input(frame: frame, nonce: Data(SHA256.hash(data: frame)), info: info, account: b.account)
    }

    /// The proof `local` and `peer` (an uncompressed SEC1 point) share for `claim`; throws
    /// NoiseFailure.invalidPublicKey for a peer that is not a curve point.
    public static func deviceProof(local: NoiseKeyPair, peer: Data, claim: DurableMessageClaimBytes.Claim) throws -> Data {
        let input = try proofInput(claim)
        let shared = try local.sharedSecret(with: peer)
        let key = HKDF<SHA256>.deriveKey(inputKeyMaterial: SymmetricKey(data: shared), salt: input.nonce, info: input.info, outputByteCount: 32)
        return try key.withUnsafeBytes { try RelayWire.proofMAC(sharedSecret: Data($0), nonce: input.nonce, accountID: input.account) }
    }

    /// False for a proof that is not exactly 32 bytes or differs; compared in constant time.
    public static func verifyDeviceProof(local: NoiseKeyPair, peer: Data, claim: DurableMessageClaimBytes.Claim, proof: Data) throws -> Bool {
        guard proof.count == 32 else { return false }
        let expected = try deviceProof(local: local, peer: peer, claim: claim)
        return zip(expected, proof).reduce(UInt8(0)) { $0 | ($1.0 ^ $1.1) } == 0
    }

    /// CryptoKit's signature is randomized and may have a high S; it is sent as low-S DER.
    public static func sign(_ claim: DurableMessageClaimBytes.Claim, with key: P256.Signing.PrivateKey) throws -> Data {
        try fromRaw(key.signature(for: DurableMessageClaimBytes.encode(claim)).rawRepresentation)
    }

    /// False for a key that is not an uncompressed curve point, non-minimal or trailing DER, high S,
    /// or a signature over any other frame.
    public static func verifySignature(_ signature: Data, of claim: DurableMessageClaimBytes.Claim, signingPublic: Data) throws -> Bool {
        let frame = try DurableMessageClaimBytes.encode(claim)
        guard signingPublic.count == 65, signingPublic.first == 4,
              let key = try? P256.Signing.PublicKey(x963Representation: signingPublic),
              let rs = strictDER(signature), !halfOrder.lexicographicallyPrecedes(rs.s),
              let parsed = try? P256.Signing.ECDSASignature(rawRepresentation: rs.r + rs.s) else { return false }
        return key.isValidSignature(parsed, for: frame)
    }

    /// CryptoKit's raw r ‖ s (64 bytes) as minimal DER with S normalized to n - S when above n / 2.
    static func fromRaw(_ raw: Data) -> Data {
        let bytes = [UInt8](raw)
        let r = Array(bytes[0 ..< 32])
        let s = Array(bytes[32 ..< 64])
        return der(r, halfOrder.lexicographicallyPrecedes(s) ? subtract(order, s) : s)
    }

    /// Minimal DER for r and s, each 32 bytes big-endian.
    static func der(_ r: [UInt8], _ s: [UInt8]) -> Data {
        func integer(_ value: [UInt8]) -> [UInt8] {
            let trimmed = Array(value.drop { $0 == 0 })
            let bytes = (trimmed.first ?? 0x80) >= 0x80 ? [0] + trimmed : trimmed
            return [2, UInt8(bytes.count)] + bytes
        }
        let body = integer(r) + integer(s)
        return Data([0x30, UInt8(body.count)] + body)
    }

    /// r and s, 32 bytes each, from strict minimal DER with both in [1, n); nil for anything else.
    static func strictDER(_ signature: Data) -> (r: [UInt8], s: [UInt8])? {
        let der = [UInt8](signature)
        guard der.count >= 8, der[0] == 0x30, der[1] < 0x80, Int(der[1]) == der.count - 2 else { return nil }
        var at = 2
        func integer() -> [UInt8]? {
            guard at + 2 <= der.count, der[at] == 2 else { return nil }
            let length = Int(der[at + 1])
            guard length > 0, length < 0x80, at + 2 + length <= der.count else { return nil }
            let content = Array(der[at + 2 ..< at + 2 + length])
            at += 2 + length
            // Positive and minimal: one leading zero exactly when the next byte has its top bit set.
            let value = Array(content.drop { $0 == 0 })
            guard let first = value.first, content.count - value.count == (first >= 0x80 ? 1 : 0),
                  value.count <= 32 else { return nil }
            let padded = [UInt8](repeating: 0, count: 32 - value.count) + value
            return padded.lexicographicallyPrecedes(order) ? padded : nil
        }
        guard let r = integer(), let s = integer(), at == der.count else { return nil }
        return (r, s)
    }

    /// a - b for 32-byte big-endian a >= b.
    static func subtract(_ a: [UInt8], _ b: [UInt8]) -> [UInt8] {
        var out = [UInt8](repeating: 0, count: 32)
        var borrow = 0
        for index in (0 ..< 32).reversed() {
            let difference = Int(a[index]) - Int(b[index]) - borrow
            out[index] = UInt8((difference + 256) % 256)
            borrow = difference < 0 ? 1 : 0
        }
        return out
    }
}
