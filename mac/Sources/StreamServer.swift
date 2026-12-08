import Foundation
import Darwin
import CoreAudio
import CryptoKit

/// UDP endpoint on port 47800. Answers discovery, pairs receivers, and sends audio to every paired
/// receiver that has sent a keepalive in the last few seconds.
///
/// Connecting: the PC sends a hello (subscribe, mode 0) signed with the pairing key; the Mac answers with
/// an ack carrying its own nonce, signed with the connection key derived from both nonces; the PC then
/// sends keepalives (subscribe, mode 1) signed with that connection key. Only then is it a receiver.
final class StreamServer {
    struct Client: Equatable {
        let key: String          // "ip:port"
        var address: sockaddr_in
        var name: String
        var lastSeen: TimeInterval
        let session: Session
        var verified: Bool       // has proven it knows the connection key

        var ip: String { String(key.split(separator: ":").first ?? "") }

        static func == (a: Client, b: Client) -> Bool { a.key == b.key && a.name == b.name }
    }

    /// A receiver's speakers, as it reports them (packet 0x07).
    struct PCSpeakers: Equatable {
        var devices: [String]
        /// -1 = Windows default, otherwise an index into `devices`, or nil when the chosen device isn't connected.
        var chosen: Int?
        /// Index into `devices` of the device it is playing on right now, if known.
        var playing: Int?
        /// Name of the chosen device when it isn't connected.
        var missingName: String?

        /// Payload: count u8, chosen u8 (0 = default, 1...n, 255 = not connected), playing u8 (0 = unknown, 1...n),
        /// then per device a UTF-8 name prefixed by its length (u8), then the missing device's name if chosen = 255.
        init?(_ bytes: [UInt8]) {
            guard bytes.count >= 3 else { return nil }
            let count = Int(bytes[0])
            var at = 3
            func string() -> String? {
                guard at < bytes.count else { return nil }
                let length = Int(bytes[at])
                guard at + 1 + length <= bytes.count else { return nil }
                defer { at += 1 + length }
                return String(decoding: bytes[(at + 1)..<(at + 1 + length)], as: UTF8.self)
            }
            var names: [String] = []
            for _ in 0..<count {
                guard let name = string() else { return nil }
                names.append(name)
            }
            devices = names
            switch Int(bytes[1]) {
            case 0: chosen = -1
            case 255: chosen = nil; missingName = string()
            case let i where i <= count: chosen = i - 1
            default: return nil
            }
            let p = Int(bytes[2])
            playing = p >= 1 && p <= count ? p - 1 : nil
        }
    }

    static let clientTimeout: TimeInterval = 4

    /// Called on the main queue whenever the set of (paired, connected) receivers changes.
    var onClientsChanged: (([Client]) -> Void)?
    /// Called on main when a receiver that doesn't know the pairing code tries to connect: name it gave, IP.
    var onUnpairedReceiver: ((String, String) -> Void)?

    /// Read on the network queue, written from main. A Bool store is atomic enough here.
    var streamingEnabled = true
    /// Asks receivers to send their microphone (an app on the Mac is using "PC Microphone").
    var micWanted = false
    /// Called on the network queue for each mic packet: seq, rate, channels, samples, frames.
    var onMicPacket: ((UInt32, Int, Int, UnsafeRawPointer, Int) -> Void)?
    /// Called on main when a receiver reports its volume slider (0...1) and mute.
    var onRemoteVolume: ((Float, Bool) -> Void)?
    /// Called on main when a receiver reports its speakers: client key, list.
    var onSpeakers: ((String, PCSpeakers) -> Void)?
    let senderName: String

    private var fd: Int32 = -1
    private var readSource: DispatchSourceRead?
    private var pruneTimer: DispatchSourceTimer?
    private let queue = DispatchQueue(label: "gulugulustream.net", qos: .userInitiated)
    private var clients: [String: Client] = [:]          // network-queue only, includes not-yet-verified ones
    private var pairingKey: SymmetricKey?                 // network-queue only
    private var unpairedNoticed: [String: TimeInterval] = [:]
    private let targetsLock = NSLock()
    private var targets: [(address: sockaddr_in, session: Session)] = []   // guarded by targetsLock

    private(set) var packetsSent: UInt64 = 0
    private(set) var sendErrors: UInt64 = 0
    private(set) var lastSendError: Int32 = 0

    init(senderName: String) {
        self.senderName = senderName
    }

    /// Sets (or changes) the pairing code. Changing it disconnects every receiver until it has the new code.
    func setPairingCode(_ code: String) {
        let key = Pairing.key(for: code)
        queue.async { [self] in
            pairingKey = key
            if !clients.isEmpty {
                clients.removeAll()
                clientsChanged()
            }
        }
    }

    func start() throws {
        fd = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
        guard fd >= 0 else { throw posixError("socket") }
        var yes: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, socklen_t(MemoryLayout<Int32>.size))
        setsockopt(fd, SOL_SOCKET, SO_BROADCAST, &yes, socklen_t(MemoryLayout<Int32>.size))
        var bufferSize: Int32 = 1 << 20
        setsockopt(fd, SOL_SOCKET, SO_SNDBUF, &bufferSize, socklen_t(MemoryLayout<Int32>.size))
        // Mark as low-latency/voice traffic so Wi-Fi gear prioritises it.
        var tos: Int32 = 0xB8
        setsockopt(fd, IPPROTO_IP, IP_TOS, &tos, socklen_t(MemoryLayout<Int32>.size))

        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = Wire.port.bigEndian
        addr.sin_addr.s_addr = INADDR_ANY
        let bound = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        guard bound == 0 else {
            let err = posixError("bind to UDP port \(Wire.port)")
            close(fd)
            fd = -1
            throw err
        }
        _ = fcntl(fd, F_SETFL, fcntl(fd, F_GETFL) | O_NONBLOCK)

        let source = DispatchSource.makeReadSource(fileDescriptor: fd, queue: queue)
        source.setEventHandler { [weak self] in self?.drainSocket() }
        source.resume()
        readSource = source

        let timer = DispatchSource.makeTimerSource(queue: queue)
        timer.schedule(deadline: .now() + 1, repeating: 1)
        timer.setEventHandler { [weak self] in self?.pruneClients() }
        timer.resume()
        pruneTimer = timer

        Log.info("listening on UDP \(Wire.port) as \"\(senderName)\"")
    }

    /// Signs one audio packet for every paired receiver and sends it. Safe to call from the capture queue.
    func send(_ packet: UnsafeRawBufferPointer) {
        targetsLock.lock()
        let current = targets
        targetsLock.unlock()
        for target in current {
            if sendTo(target.session.seal(packet), target.address) < 0 {
                sendErrors &+= 1
                lastSendError = errno
            } else {
                packetsSent &+= 1
            }
        }
    }

    /// Sends the Mac's volume slider position to every receiver.
    func sendVolume(_ value: Float, muted: Bool) {
        var packet = Wire.header(Wire.volume)
        withUnsafeBytes(of: value.bitPattern.littleEndian) { packet.append(contentsOf: $0) }
        packet.append(muted ? 1 : 0)
        queue.async { [self] in
            for client in clients.values where client.verified {
                _ = sendTo(client.session.seal(packet), client.address)
            }
        }
    }

    /// Asks one receiver to play on the speakers with this name ("" = Windows default).
    func chooseSpeakers(_ name: String, clientKey: String) {
        var packet = Wire.header(Wire.chooseSpeakers)
        packet.append(contentsOf: Array(name.utf8.prefix(200)))
        queue.async { [self] in
            guard let client = clients[clientKey], client.verified else { return }
            _ = sendTo(client.session.seal(packet), client.address)
        }
    }

    /// Tells every receiver the current state (e.g. after pausing) without waiting for its next keepalive.
    func broadcastState() {
        queue.async { [self] in
            for client in clients.values where client.verified { sendAck(client) }
        }
    }

    // MARK: - Network queue

    private func drainSocket() {
        var buffer = [UInt8](repeating: 0, count: 2048)
        while true {
            var from = sockaddr_in()
            var fromLength = socklen_t(MemoryLayout<sockaddr_in>.size)
            let count = buffer.withUnsafeMutableBytes { raw in
                withUnsafeMutablePointer(to: &from) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                        recvfrom(fd, raw.baseAddress, raw.count, 0, $0, &fromLength)
                    }
                }
            }
            if count <= 0 { break }
            handle(Array(buffer[0..<count]), from: from)
        }
    }

    private func handle(_ bytes: [UInt8], from: sockaddr_in) {
        guard bytes.count >= Wire.headerSize, Array(bytes.prefix(4)) == Wire.magic else { return }
        let type = bytes[4]
        let key = Self.describe(from)
        if type == Wire.discover {
            sendAnnounce(to: from)
            return
        }
        guard bytes[5] == Wire.version else { return }     // a receiver from an older, incompatible version
        if type == Wire.subscribe {
            handleSubscribe(bytes, from: from, key: key)
            return
        }

        // Everything else must come from a paired receiver and carry a valid signature.
        guard let client = clients[key], client.verified,
              let (length, counter) = WireCrypto.open(bytes, key: client.session.key) else { return }
        if type != Wire.micAudio {
            guard counter > client.session.lastControlCounter else { return }   // a replayed packet
            client.session.lastControlCounter = counter
        }
        let body = Array(bytes[Wire.headerSize..<length])

        switch type {
        case Wire.micAudio:
            guard body.count >= 12 else { return }
            clients[key]?.lastSeen = ProcessInfo.processInfo.systemUptime
            let seq = UInt32(body[0]) | UInt32(body[1]) << 8 | UInt32(body[2]) << 16 | UInt32(body[3]) << 24
            let rate = Int(UInt32(body[4]) | UInt32(body[5]) << 8 | UInt32(body[6]) << 16 | UInt32(body[7]) << 24)
            let channels = Int(body[8])
            let bits = Int(body[9])
            let frames = Int(UInt16(body[10]) | UInt16(body[11]) << 8)
            guard bits == 16, (1...2).contains(channels), (8000...192000).contains(rate),
                  12 + frames * channels * 2 <= body.count else { return }
            body.withUnsafeBytes { raw in
                onMicPacket?(seq, rate, channels, raw.baseAddress! + 12, frames)
            }
        case Wire.volume:
            guard body.count >= 5 else { return }
            let bits = UInt32(body[0]) | UInt32(body[1]) << 8 | UInt32(body[2]) << 16 | UInt32(body[3]) << 24
            let value = Float(bitPattern: bits)
            let muted = body[4] != 0
            guard value.isFinite, (0...1).contains(value) else { return }
            DispatchQueue.main.async { [weak self] in self?.onRemoteVolume?(value, muted) }
        case Wire.speakers:
            guard let list = PCSpeakers(body) else { return }
            DispatchQueue.main.async { [weak self] in self?.onSpeakers?(key, list) }
        case Wire.bye:
            clients.removeValue(forKey: key)
            Log.info("receiver left: \(client.name) @ \(key)")
            clientsChanged()
        default:
            break
        }
    }

    /// Subscribe body: mode u8 (0 = hello, signed with the pairing key; 1 = keepalive, signed with the
    /// connection key), the PC's nonce (16 bytes), then the PC's name (UTF-8).
    private func handleSubscribe(_ bytes: [UInt8], from: sockaddr_in, key: String) {
        let nonceStart = Wire.headerSize + 1
        let nameStart = nonceStart + WireCrypto.nonceSize
        guard bytes.count >= nameStart + WireCrypto.trailerSize else { return }
        let mode = bytes[Wire.headerSize]
        let pcNonce = Array(bytes[nonceStart..<nameStart])
        let now = ProcessInfo.processInfo.systemUptime

        if mode == 0 {
            guard let pairingKey else { return }
            guard let (length, _) = WireCrypto.open(bytes, key: pairingKey) else {
                let claimed = nameStart <= bytes.count - WireCrypto.trailerSize
                    ? String(decoding: bytes[nameStart..<(bytes.count - WireCrypto.trailerSize)], as: UTF8.self) : ""
                noticeUnpaired(name: claimed, key: key)
                return
            }
            if let existing = clients[key], existing.session.pcNonce == pcNonce {
                sendAck(existing)   // the PC didn't get our ack: send it again
                return
            }
            let name = String(decoding: bytes[nameStart..<length], as: UTF8.self)
            let replacedVerified = clients[key]?.verified == true
            let client = Client(key: key, address: from, name: name.isEmpty ? key : name, lastSeen: now,
                                session: Session(pairing: pairingKey, pcNonce: pcNonce), verified: false)
            clients[key] = client
            if replacedVerified { clientsChanged() }
            sendAck(client)
            return
        }

        guard var client = clients[key], client.session.pcNonce == pcNonce,
              let (length, counter) = WireCrypto.open(bytes, key: client.session.key) else {
            // A connection we don't know (for example, this app restarted): ask the PC to say hello again.
            sendAnnounce(to: from)
            return
        }
        guard counter > client.session.lastControlCounter else { return }
        client.session.lastControlCounter = counter
        let name = String(decoding: bytes[nameStart..<length], as: UTF8.self)
        let changed = !client.verified || (!name.isEmpty && name != client.name)
        client.verified = true
        if !name.isEmpty { client.name = name }
        client.lastSeen = now
        client.address = from
        clients[key] = client
        sendAck(client)
        if changed {
            Log.info("receiver subscribed: \(client.name) @ \(key)")
            clientsChanged()
        }
    }

    private func noticeUnpaired(name: String, key: String) {
        let ip = String(key.split(separator: ":").first ?? "")
        let now = ProcessInfo.processInfo.systemUptime
        let label = name.isEmpty ? ip : name
        if now - (unpairedNoticed[ip] ?? -1000) > 60 {
            Log.info("receiver \"\(label)\" at \(ip) isn't paired: its pairing code doesn't match")
            unpairedNoticed[ip] = now
            if unpairedNoticed.count > 50 { unpairedNoticed.removeAll() }
        }
        DispatchQueue.main.async { [weak self] in self?.onUnpairedReceiver?(label, ip) }
    }

    /// Ack body: flags u8, the Mac's nonce (16 bytes), the Mac's name. Signed with the connection key.
    private func sendAck(_ client: Client) {
        var packet = Wire.header(Wire.ack)
        packet.append((streamingEnabled ? Wire.flagStreamingEnabled : 0) | (micWanted ? Wire.flagMicWanted : 0))
        packet.append(contentsOf: client.session.macNonce)
        packet.append(contentsOf: Array(senderName.utf8.prefix(200)))
        _ = sendTo(client.session.seal(packet), client.address)
    }

    /// Announce: the Mac's name only, unsigned. Tells a PC that a Mac is here (and that it should say hello).
    private func sendAnnounce(to address: sockaddr_in) {
        var packet = Wire.header(Wire.announce)
        packet.append(contentsOf: Array(senderName.utf8.prefix(200)))
        _ = sendTo(packet, address)
    }

    private func sendTo(_ bytes: [UInt8], _ address: sockaddr_in) -> Int {
        var target = address
        return bytes.withUnsafeBytes { raw in
            withUnsafePointer(to: &target) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    sendto(fd, raw.baseAddress, raw.count, 0, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
                }
            }
        }
    }

    private func pruneClients() {
        let now = ProcessInfo.processInfo.systemUptime
        let stale = clients.values.filter { now - $0.lastSeen > Self.clientTimeout }
        guard !stale.isEmpty else { return }
        for client in stale {
            clients.removeValue(forKey: client.key)
            if client.verified { Log.info("receiver timed out: \(client.name) @ \(client.key)") }
        }
        if stale.contains(where: { $0.verified }) { clientsChanged() }
    }

    private func clientsChanged() {
        let snapshot = clients.values.filter { $0.verified }.sorted { $0.key < $1.key }
        targetsLock.lock()
        targets = snapshot.map { ($0.address, $0.session) }
        targetsLock.unlock()
        DispatchQueue.main.async { [weak self] in self?.onClientsChanged?(snapshot) }
    }

    private static func describe(_ addr: sockaddr_in) -> String {
        var a = addr.sin_addr
        var text = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
        inet_ntop(AF_INET, &a, &text, socklen_t(INET_ADDRSTRLEN))
        let ip = String(cString: text)
        return "\(ip):\(UInt16(bigEndian: addr.sin_port))"
    }

    private func posixError(_ what: String) -> NSError {
        NSError(domain: NSPOSIXErrorDomain, code: Int(errno),
                userInfo: [NSLocalizedDescriptionKey: "\(what): \(String(cString: strerror(errno)))"])
    }
}

/// Turns the tap's float buffers into 16-bit stereo UDP packets of at most 240 frames.
/// Called on the capture queue only.
final class AudioPacketizer {
    private var sequence: UInt32 = 0
    private let packet: UnsafeMutableRawPointer
    private let capacity = Wire.audioHeaderSize + Wire.maxFramesPerPacket * 4

    /// Peak level of recent audio (0...1), read by the UI for the level indicator.
    private(set) var recentPeak: Float = 0
    /// Number of capture callbacks so far; the UI's watchdog restarts capture if it stops moving.
    private(set) var callbackCount: UInt64 = 0
    private var peakAccumulator: Float = 0
    private var framesSincePeak = 0

    init() {
        packet = UnsafeMutableRawPointer.allocate(byteCount: capacity, alignment: 4)
        let header = Wire.header(Wire.audio)
        for (i, byte) in header.enumerated() { packet.storeBytes(of: byte, toByteOffset: i, as: UInt8.self) }
    }

    deinit { packet.deallocate() }

    func process(_ input: UnsafePointer<AudioBufferList>, format: AudioStreamBasicDescription,
                 send: (UnsafeRawBufferPointer) -> Void) {
        callbackCount &+= 1
        let buffers = UnsafeMutableAudioBufferListPointer(UnsafeMutablePointer(mutating: input))
        guard buffers.count > 0,
              format.mFormatFlags & kAudioFormatFlagIsFloat != 0,
              format.mBitsPerChannel == 32,
              let first = buffers[0].mData else { return }

        let nonInterleaved = format.mFormatFlags & kAudioFormatFlagIsNonInterleaved != 0
        let left: UnsafePointer<Float>
        let right: UnsafePointer<Float>
        let stride: Int
        let frames: Int
        if nonInterleaved {
            left = UnsafePointer(first.assumingMemoryBound(to: Float.self))
            if buffers.count > 1, let second = buffers[1].mData {
                right = UnsafePointer(second.assumingMemoryBound(to: Float.self))
            } else {
                right = left
            }
            stride = 1
            frames = Int(buffers[0].mDataByteSize) / 4
        } else {
            let channels = max(1, Int(buffers[0].mNumberChannels))
            left = UnsafePointer(first.assumingMemoryBound(to: Float.self))
            right = channels > 1 ? left + 1 : left
            stride = channels
            frames = Int(buffers[0].mDataByteSize) / (4 * channels)
        }
        guard frames > 0 else { return }

        let sampleRate = UInt32(format.mSampleRate.rounded())
        let samples = (packet + Wire.audioHeaderSize).assumingMemoryBound(to: Int16.self)
        var peak = peakAccumulator
        var offset = 0
        while offset < frames {
            let count = min(Wire.maxFramesPerPacket, frames - offset)
            packet.storeBytes(of: sequence.littleEndian, toByteOffset: 8, as: UInt32.self)
            packet.storeBytes(of: sampleRate.littleEndian, toByteOffset: 12, as: UInt32.self)
            packet.storeBytes(of: UInt8(2), toByteOffset: 16, as: UInt8.self)
            packet.storeBytes(of: UInt8(16), toByteOffset: 17, as: UInt8.self)
            packet.storeBytes(of: UInt16(count).littleEndian, toByteOffset: 18, as: UInt16.self)
            for i in 0..<count {
                let index = (offset + i) * stride
                let l = left[index]
                let r = right[index]
                peak = max(peak, abs(l), abs(r))
                samples[2 * i] = Self.toInt16(l).littleEndian
                samples[2 * i + 1] = Self.toInt16(r).littleEndian
            }
            send(UnsafeRawBufferPointer(start: packet, count: Wire.audioHeaderSize + count * 4))
            sequence &+= 1
            offset += count
        }

        framesSincePeak += frames
        if framesSincePeak >= Int(format.mSampleRate / 4) {
            recentPeak = peak
            peak = 0
            framesSincePeak = 0
        }
        peakAccumulator = peak
    }

    @inline(__always)
    private static func toInt16(_ x: Float) -> Int16 {
        let clamped = min(1, max(-1, x))
        return Int16((clamped * 32767).rounded())
    }
}
