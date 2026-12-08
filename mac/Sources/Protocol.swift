import Foundation

/// Wire protocol shared with the Windows receiver (see README.md).
///
/// Every UDP datagram starts with an 8-byte header:
///   0..3  magic "ASTR"
///   4     packet type
///   5     protocol version (2)
///   6..7  reserved (0)
///
/// Every packet except discover and announce is signed: it ends with a counter (UInt32 LE) and a 16-byte
/// tag, see WireCrypto in Pairing.swift. Only paired computers (same pairing code) can talk to each other.
///
/// The Windows receiver always talks first (discover / subscribe), and the Mac answers
/// from the same UDP port, so the Windows firewall never sees unsolicited inbound traffic.
enum Wire {
    static let port: UInt16 = 47800
    static let magic: [UInt8] = Array("ASTR".utf8)
    static let version: UInt8 = 2
    static let headerSize = 8

    // Receiver -> sender
    static let discover: UInt8 = 0x01   // broadcast: "is there a Mac out there?"
    static let subscribe: UInt8 = 0x03  // hello / keepalive, every second: mode, PC nonce, receiver name (UTF-8)
    static let bye: UInt8 = 0x04        // receiver is going away
    static let micAudio: UInt8 = 0x11   // PC microphone frames, same layout as `audio` (channels may be 1)
    static let speakers: UInt8 = 0x07   // the PC's speaker list and which one is chosen, see StreamServer.PCSpeakers

    // Both directions
    static let volume: UInt8 = 0x06     // volume slider position: Float32 LE 0...1, then mute (UInt8)

    // Sender -> receiver
    static let announce: UInt8 = 0x02   // reply to discover, unsigned; payload = sender name (UTF-8)
    static let ack: UInt8 = 0x05        // reply to subscribe; payload = flags(1) + Mac nonce(16) + sender name
    static let audio: UInt8 = 0x10      // audio frames, see AudioPacketizer
    static let chooseSpeakers: UInt8 = 0x08 // play on these PC speakers; payload = device name (UTF-8), empty = Windows default

    /// Audio packet layout after the 8-byte header:
    ///   8..11   sequence number (UInt32 LE)
    ///   12..15  sample rate (UInt32 LE)
    ///   16      channels (always 2)
    ///   17      bits per sample (always 16)
    ///   18..19  frame count (UInt16 LE)
    ///   20..    interleaved Int16 LE samples
    static let audioHeaderSize = 20
    static let maxFramesPerPacket = 240   // 960 bytes of audio + 20 header + 20 signature: fits any MTU

    static let flagStreamingEnabled: UInt8 = 0x01
    static let flagMicWanted: UInt8 = 0x02          // an app on the Mac is recording from "PC Microphone"

    static func header(_ type: UInt8) -> [UInt8] {
        magic + [type, version, 0, 0]
    }
}
