import Foundation
import CoreAudio
import AudioToolbox
import os

/// The PC's microphone on the Mac.
///
/// The PCMicrophone driver (see mac/driver) adds two devices that share one buffer:
///   "PC Microphone"       visible input device that apps record from
///   "PC Microphone Feed"  hidden output device that we play the PC's mic audio into
///
/// We watch whether any app is recording from "PC Microphone". Only then do we ask the PC to
/// send its mic (so the mic isn't streamed when nobody listens) and play it into the feed device.
enum PCMicrophone {
    static let inputUID = "PCMicrophone_UID"
    static let feedUID = "PCMicrophone_2_UID"

    static func device(uid: String) -> AudioObjectID? {
        var address = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyTranslateUIDToDevice,
                                                 mScope: kAudioObjectPropertyScopeGlobal,
                                                 mElement: kAudioObjectPropertyElementMain)
        var cfUID = uid as CFString
        var device = AudioObjectID(kAudioObjectUnknown)
        var size = UInt32(MemoryLayout<AudioObjectID>.size)
        let status = withUnsafePointer(to: &cfUID) {
            AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &address,
                                       UInt32(MemoryLayout<CFString>.size), $0, &size, &device)
        }
        return status == noErr && device != kAudioObjectUnknown ? device : nil
    }

    static var isInstalled: Bool { device(uid: inputUID) != nil }

    /// True while at least one app is recording from "PC Microphone".
    static func isInUse() -> Bool {
        guard let device = device(uid: inputUID) else { return false }
        // "Somewhere" = in any process. (DeviceIsRunning only reports this process's own IO.)
        var address = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyDeviceIsRunningSomewhere,
                                                 mScope: kAudioObjectPropertyScopeGlobal,
                                                 mElement: kAudioObjectPropertyElementMain)
        var running: UInt32 = 0
        var size = UInt32(MemoryLayout<UInt32>.size)
        guard AudioObjectGetPropertyData(device, &address, 0, nil, &size, &running) == noErr else { return false }
        return running != 0
    }

    static func nominalSampleRate(_ device: AudioObjectID) -> Double {
        var address = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyNominalSampleRate,
                                                 mScope: kAudioObjectPropertyScopeGlobal,
                                                 mElement: kAudioObjectPropertyElementMain)
        var rate: Float64 = 0
        var size = UInt32(MemoryLayout<Float64>.size)
        guard AudioObjectGetPropertyData(device, &address, 0, nil, &size, &rate) == noErr, rate > 0 else { return 48000 }
        return rate
    }
}

/// Jitter buffer for the PC's mic plus a windowed-sinc resampler whose ratio is nudged
/// (at most ±0.3%) to keep the buffer at its target, absorbing the PC/Mac clock drift.
/// `push` runs on the network queue, `read` on the audio thread; both hold a short lock.
final class MicBuffer {
    private static let capacity = 1 << 16          // frames (~1.4 s at 48 kHz)
    private static let mask = capacity - 1
    private static let half = 32                   // 64-tap sinc
    private static let phases = 512

    private let ring = UnsafeMutablePointer<Float>.allocate(capacity: MicBuffer.capacity)
    private let lock = UnsafeMutablePointer<os_unfair_lock>.allocate(capacity: 1)
    private var writeFrame: Int64 = 0
    private var readPos: Double = 0
    private var playing = false
    private var haveSeq = false
    private var expectedSeq: UInt32 = 0
    private var lateRun = 0
    private var sourceRate = 0
    private var avgFill = 0.0
    private var table: [Float] = []
    private var tableSrc = 0, tableDst = 0

    var targetMs = 30.0

    // Stats, read by the UI without the lock (approximate is fine).
    private(set) var packets = 0
    private(set) var lost = 0
    private(set) var underruns = 0
    private(set) var peak: Float = 0
    private(set) var lastPacketUptime: TimeInterval = 0

    init() {
        ring.initialize(repeating: 0, count: MicBuffer.capacity)
        lock.initialize(to: os_unfair_lock())
    }

    deinit {
        ring.deallocate()
        lock.deallocate()
    }

    func clear() {
        os_unfair_lock_lock(lock)
        writeFrame = 0; readPos = 0; playing = false; haveSeq = false
        os_unfair_lock_unlock(lock)
    }

    /// One mic packet: Int16 LE samples, `channels` interleaved (mixed down to mono here).
    func push(seq: UInt32, rate: Int, channels: Int, samples: UnsafeRawPointer, frames: Int) {
        os_unfair_lock_lock(lock)
        defer { os_unfair_lock_unlock(lock) }
        lastPacketUptime = ProcessInfo.processInfo.systemUptime
        if rate != sourceRate {
            sourceRate = rate
            writeFrame = 0; readPos = 0; playing = false; haveSeq = false
        }
        if haveSeq {
            let diff = Int32(bitPattern: seq &- expectedSeq)
            if diff < 0 && diff > -2000 {
                lateRun += 1
                if lateRun < 20 { return }      // duplicate / reordered packet
            } else if diff > 0 && diff <= 50 {
                lost += Int(diff)
                for _ in 0..<(Int(diff) * frames) {   // keep timing: silence for lost packets
                    ring[Int(writeFrame & Int64(MicBuffer.mask))] = 0
                    writeFrame += 1
                }
            }
        }
        expectedSeq = seq &+ 1
        haveSeq = true
        lateRun = 0
        packets += 1

        var p = peak
        for i in 0..<frames {
            var sum: Float = 0
            for c in 0..<channels {
                let raw = samples.loadUnaligned(fromByteOffset: (i * channels + c) * 2, as: Int16.self)
                sum += Float(Int16(littleEndian: raw)) / 32768
            }
            let v = sum / Float(channels)
            ring[Int(writeFrame & Int64(MicBuffer.mask))] = v
            writeFrame += 1
            p = max(p, abs(v))
        }
        peak = p
        if writeFrame - Int64(readPos) > Int64(MicBuffer.capacity - 4096) {
            readPos = Double(writeFrame) - targetFrames()
        }
    }

    private func targetFrames() -> Double { max(256, targetMs * Double(sourceRate) / 1000) }

    /// Fills `out` with `frames` interleaved stereo float frames (mono mic on both channels).
    func read(into out: UnsafeMutablePointer<Float>, frames: Int, outputRate: Int) {
        os_unfair_lock_lock(lock)
        defer { os_unfair_lock_unlock(lock) }
        peak *= 0.97
        var o = 0
        defer {
            if o < frames { (out + 2 * o).update(repeating: 0, count: 2 * (frames - o)) }
        }
        guard sourceRate > 0 else { return }
        if table.isEmpty || tableSrc != sourceRate || tableDst != outputRate { buildTable(sourceRate, outputRate) }

        let target = targetFrames()
        var fill = Double(writeFrame) - readPos
        if !playing {
            guard fill >= target + Double(MicBuffer.half) else { return }
            playing = true
            readPos = Double(writeFrame) - target
            avgFill = target
            fill = target
        }
        let maxFill = target + max(target, 0.12 * Double(sourceRate))
        if fill > maxFill {
            readPos = Double(writeFrame) - target
            avgFill = target
            fill = target
        }
        avgFill += (fill - avgFill) * 0.01
        let adjust = min(0.003, max(-0.003, (avgFill - target) / target * 0.002))
        let step = Double(sourceRate) / Double(outputRate) * (1 + adjust)

        let taps = 2 * MicBuffer.half
        table.withUnsafeBufferPointer { t in
            while o < frames {
                let i0 = Int64(readPos.rounded(.down))
                if i0 + Int64(MicBuffer.half) >= writeFrame {
                    playing = false          // ran dry: silence until refilled to the target
                    underruns += 1
                    return
                }
                let ph = (readPos - Double(i0)) * Double(MicBuffer.phases)
                let p = Int(ph)
                let a = Float(ph - Double(p))
                let t0 = p * taps, t1 = t0 + taps
                let start = i0 - Int64(MicBuffer.half) + 1
                var v: Float = 0
                for k in 0..<taps {
                    let c = t[t0 + k] + (t[t1 + k] - t[t0 + k]) * a
                    v += ring[Int((start + Int64(k)) & Int64(MicBuffer.mask))] * c
                }
                out[2 * o] = v
                out[2 * o + 1] = v
                readPos += step
                o += 1
            }
        }
    }

    private func buildTable(_ src: Int, _ dst: Int) {
        let taps = 2 * MicBuffer.half
        let cutoff = min(1.0, Double(dst) / Double(src)) * 0.96
        var t = [Float](repeating: 0, count: (MicBuffer.phases + 1) * taps)
        for p in 0...MicBuffer.phases {
            let frac = Double(p) / Double(MicBuffer.phases)
            var sum = 0.0
            var row = [Double](repeating: 0, count: taps)
            for k in 0..<taps {
                let x = Double(k - MicBuffer.half + 1) - frac
                let sinc = abs(x) < 1e-9 ? 1.0 : sin(.pi * cutoff * x) / (.pi * cutoff * x)
                let wx = x / Double(MicBuffer.half)
                let w = abs(wx) >= 1 ? 0 : 0.42 + 0.5 * cos(.pi * wx) + 0.08 * cos(2 * .pi * wx)
                row[k] = cutoff * sinc * w
                sum += row[k]
            }
            for k in 0..<taps { t[p * taps + k] = Float(row[k] / sum) }
        }
        table = t
        tableSrc = src
        tableDst = dst
    }
}

/// Plays the mic buffer into the hidden "PC Microphone Feed" device.
final class MicFeedOutput {
    private var unit: AudioUnit?
    let buffer: MicBuffer
    fileprivate var outputRate = 48000
    fileprivate var renderCount: UInt64 = 0
    private var lastRenderCount: UInt64 = 0
    private var stalledChecks = 0

    var isRunning: Bool { unit != nil }

    init(buffer: MicBuffer) { self.buffer = buffer }

    func start() throws {
        stop()
        guard let device = PCMicrophone.device(uid: PCMicrophone.feedUID) else {
            throw CaptureError(what: "find PC Microphone Feed device", status: -1)
        }
        var description = AudioComponentDescription(componentType: kAudioUnitType_Output,
                                                    componentSubType: kAudioUnitSubType_HALOutput,
                                                    componentManufacturer: kAudioUnitManufacturer_Apple,
                                                    componentFlags: 0, componentFlagsMask: 0)
        guard let component = AudioComponentFindNext(nil, &description) else {
            throw CaptureError(what: "find HAL output unit", status: -1)
        }
        var newUnit: AudioUnit?
        try checkStatus(AudioComponentInstanceNew(component, &newUnit), "AudioComponentInstanceNew")
        guard let au = newUnit else { throw CaptureError(what: "AudioComponentInstanceNew", status: -1) }
        unit = au

        var deviceID = device
        try checkStatus(AudioUnitSetProperty(au, kAudioOutputUnitProperty_CurrentDevice, kAudioUnitScope_Global, 0,
                                             &deviceID, UInt32(MemoryLayout<AudioObjectID>.size)), "set feed device")
        outputRate = Int(PCMicrophone.nominalSampleRate(device).rounded())
        var format = AudioStreamBasicDescription(mSampleRate: Double(outputRate), mFormatID: kAudioFormatLinearPCM,
                                                 mFormatFlags: kAudioFormatFlagIsFloat | kAudioFormatFlagIsPacked,
                                                 mBytesPerPacket: 8, mFramesPerPacket: 1, mBytesPerFrame: 8,
                                                 mChannelsPerFrame: 2, mBitsPerChannel: 32, mReserved: 0)
        try checkStatus(AudioUnitSetProperty(au, kAudioUnitProperty_StreamFormat, kAudioUnitScope_Input, 0,
                                             &format, UInt32(MemoryLayout<AudioStreamBasicDescription>.size)), "set feed format")
        var callback = AURenderCallbackStruct(inputProc: micRenderCallback,
                                              inputProcRefCon: Unmanaged.passUnretained(self).toOpaque())
        try checkStatus(AudioUnitSetProperty(au, kAudioUnitProperty_SetRenderCallback, kAudioUnitScope_Input, 0,
                                             &callback, UInt32(MemoryLayout<AURenderCallbackStruct>.size)), "set render callback")
        try checkStatus(AudioUnitInitialize(au), "AudioUnitInitialize")
        try checkStatus(AudioOutputUnitStart(au), "AudioOutputUnitStart")
        stalledChecks = 0
        Log.info("mic feed started at \(outputRate) Hz")
    }

    func stop() {
        guard let au = unit else { return }
        AudioOutputUnitStop(au)
        AudioUnitUninitialize(au)
        AudioComponentInstanceDispose(au)
        unit = nil
        Log.info("mic feed stopped")
    }

    /// Called once a second: true if the output stopped rendering (e.g. Core Audio restarted).
    func isStalled() -> Bool {
        guard unit != nil else { return false }
        let count = renderCount
        stalledChecks = count == lastRenderCount ? stalledChecks + 1 : 0
        lastRenderCount = count
        return stalledChecks >= 3
    }

    private func checkStatus(_ status: OSStatus, _ what: String) throws {
        if status != noErr { throw CaptureError(what: what, status: status) }
    }
}

private let micRenderCallback: AURenderCallback = { refCon, _, _, _, frames, ioData in
    let output = Unmanaged<MicFeedOutput>.fromOpaque(refCon).takeUnretainedValue()
    output.renderCount &+= 1
    guard let ioData else { return noErr }
    let buffers = UnsafeMutableAudioBufferListPointer(ioData)
    guard let data = buffers[0].mData else { return noErr }
    output.buffer.read(into: data.assumingMemoryBound(to: Float.self), frames: Int(frames), outputRate: output.outputRate)
    return noErr
}
