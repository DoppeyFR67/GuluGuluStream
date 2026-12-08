import Foundation
import CryptoKit

/// Pairing: the Mac makes a random code (80 bits, shown as XXXX-XXXX-XXXX-XXXX) that the user types once
/// on each PC. Both sides turn the code into the same key; every packet after discovery is signed with it
/// (more precisely, with a per-connection key derived from it), so a device that doesn't know the code can't
/// get the Mac's audio, the PC's microphone, or change volume or speakers.
enum Pairing {
    /// Crockford base32: no I, L, O or U, so the code can't be misread.
    private static let alphabet = Array("0123456789ABCDEFGHJKMNPQRSTVWXYZ")

    static func newCode() -> String {
        var generator = SystemRandomNumberGenerator()   // cryptographically secure on Apple platforms
        var bits: UInt64 = 0, count = 0
        var chars: [Character] = []
        for _ in 0..<10 {
            bits = bits << 8 | UInt64(UInt8.random(in: 0...255, using: &generator))
            count += 8
            while count >= 5 {
                count -= 5
                chars.append(alphabet[Int(bits >> UInt64(count) & 31)])
            }
        }
        return format(String(chars))
    }

    /// Upper-case, without separators; O reads as 0 and I/L as 1. Returns nil unless it is 16 valid characters.
    static func normalize(_ code: String) -> String? {
        var out = ""
        for c in code.uppercased() {
            switch c {
            case "O": out.append("0")
            case "I", "L": out.append("1")
            case _ where alphabet.contains(c): out.append(c)
            case " ", "-", "_", ".": continue
            default: return nil
            }
        }
        return out.count == 16 ? out : nil
    }

    static func format(_ code: String) -> String {
        guard let n = normalize(code) else { return code }
        let chars = Array(n)
        return stride(from: 0, to: 16, by: 4).map { String(chars[$0..<$0 + 4]) }.joined(separator: "-")
    }

    static func key(for code: String) -> SymmetricKey? {
        guard let n = normalize(code) else { return nil }
        return SymmetricKey(data: SHA256.hash(data: Data("AudioStream pairing v2:\(n)".utf8)))
    }
}

/// Signing of packets: [header][body][counter u32 LE][first 16 bytes of HMAC-SHA256(key, header+body+counter)].
enum WireCrypto {
    static let nonceSize = 16
    static let tagSize = 16
    static let trailerSize = 4 + tagSize

    static func nonce() -> [UInt8] {
        var generator = SystemRandomNumberGenerator()
        return (0..<nonceSize).map { _ in UInt8.random(in: 0...255, using: &generator) }
    }

    /// The key for one connection: both sides contribute a fresh nonce, so old packets can't be replayed.
    static func sessionKey(pairing: SymmetricKey, pcNonce: [UInt8], macNonce: [UInt8]) -> SymmetricKey {
        var hmac = HMAC<SHA256>(key: pairing)
        hmac.update(data: Array("session".utf8))
        hmac.update(data: pcNonce)
        hmac.update(data: macNonce)
        return SymmetricKey(data: Data(hmac.finalize()))
    }

    static func seal(_ packet: UnsafeRawBufferPointer, counter: UInt32, key: SymmetricKey) -> [UInt8] {
        var out = [UInt8](packet)
        withUnsafeBytes(of: counter.littleEndian) { out.append(contentsOf: $0) }
        let tag = out.withUnsafeBytes { HMAC<SHA256>.authenticationCode(for: $0, using: key) }
        out.append(contentsOf: Array(tag).prefix(tagSize))
        return out
    }

    /// Checks the signature. Returns the length of header + body and the sender's counter, or nil.
    static func open(_ data: [UInt8], key: SymmetricKey) -> (length: Int, counter: UInt32)? {
        guard data.count >= 8 + trailerSize else { return nil }
        let signed = data.count - tagSize
        let expected = data.withUnsafeBytes {
            Array(HMAC<SHA256>.authenticationCode(for: UnsafeRawBufferPointer(rebasing: $0[0..<signed]), using: key))
        }
        var difference: UInt8 = 0
        for i in 0..<tagSize { difference |= expected[i] ^ data[signed + i] }
        guard difference == 0 else { return nil }
        let c = signed - 4
        let counter = UInt32(data[c]) | UInt32(data[c + 1]) << 8 | UInt32(data[c + 2]) << 16 | UInt32(data[c + 3]) << 24
        return (c, counter)
    }
}

/// One receiver's connection keys. Its send counter is shared by the capture queue (audio) and the
/// network queue (control packets), hence the lock.
final class Session {
    let key: SymmetricKey
    let pcNonce: [UInt8]
    let macNonce: [UInt8]
    /// Highest counter seen on a control packet from the PC (network queue only).
    var lastControlCounter: UInt32 = 0
    private var sendCounter: UInt32 = 0
    private let lock = NSLock()

    init(pairing: SymmetricKey, pcNonce: [UInt8]) {
        self.pcNonce = pcNonce
        macNonce = WireCrypto.nonce()
        key = WireCrypto.sessionKey(pairing: pairing, pcNonce: pcNonce, macNonce: macNonce)
    }

    func seal(_ packet: UnsafeRawBufferPointer) -> [UInt8] {
        lock.lock()
        sendCounter &+= 1
        let counter = sendCounter
        lock.unlock()
        return WireCrypto.seal(packet, counter: counter, key: key)
    }

    func seal(_ packet: [UInt8]) -> [UInt8] {
        packet.withUnsafeBytes { seal($0) }
    }
}
