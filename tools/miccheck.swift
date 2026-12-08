// Records from "PC Microphone" for a few seconds, the way a call app would, and prints the
// level once a second. Opening the device is what makes GuluGuluStream ask the PC for its mic.
// Build: swiftc -O tools/miccheck.swift -o /tmp/miccheck      Usage: /tmp/miccheck [seconds]
import CoreAudio
import Foundation

func deviceID(uid: String) -> AudioObjectID? {
    var address = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyTranslateUIDToDevice,
                                             mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
    var cfUID = uid as CFString
    var device = AudioObjectID(0)
    var size = UInt32(MemoryLayout<AudioObjectID>.size)
    let status = withUnsafePointer(to: &cfUID) {
        AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &address,
                                   UInt32(MemoryLayout<CFString>.size), $0, &size, &device)
    }
    return status == noErr && device != 0 ? device : nil
}

let seconds = CommandLine.arguments.count > 1 ? Int(CommandLine.arguments[1]) ?? 6 : 6
guard let device = deviceID(uid: "PCMicrophone_UID") else { print("PC Microphone is not installed"); exit(1) }

let lock = NSLock()
var frames = 0
var peak: Float = 0
var procID: AudioDeviceIOProcID?
let queue = DispatchQueue(label: "miccheck.io")
var status = AudioDeviceCreateIOProcIDWithBlock(&procID, device, queue) { _, input, _, _, _ in
    var localPeak: Float = 0
    var localFrames = 0
    for buffer in UnsafeMutableAudioBufferListPointer(UnsafeMutablePointer(mutating: input)) {
        guard let data = buffer.mData else { continue }
        let count = Int(buffer.mDataByteSize) / MemoryLayout<Float>.size
        let samples = data.assumingMemoryBound(to: Float.self)
        localFrames += count / max(1, Int(buffer.mNumberChannels))
        for i in 0..<count { localPeak = max(localPeak, abs(samples[i])) }
    }
    lock.lock(); frames += localFrames; peak = max(peak, localPeak); lock.unlock()
}
guard status == noErr, let procID else { print("could not open PC Microphone (\(status))"); exit(1) }
status = AudioDeviceStart(device, procID)
guard status == noErr else { print("could not start PC Microphone (\(status))"); exit(1) }

var maxPeak: Float = 0
for second in 1...seconds {
    Thread.sleep(forTimeInterval: 1)
    lock.lock(); let f = frames, p = peak; frames = 0; peak = 0; lock.unlock()
    maxPeak = max(maxPeak, p)
    let level = p < 0.0001 ? "silent" : String(format: "%.0f dB", 20 * log10(p))
    print("\(second)s: \(f) frames, peak \(level)")
}
AudioDeviceStop(device, procID)
AudioDeviceDestroyIOProcID(device, procID)
print(maxPeak < 0.0001 ? "RESULT: only silence (is the PC sending its mic?)" : String(format: "RESULT: sound, peak %.0f dB", 20 * log10(maxPeak)))
exit(maxPeak < 0.0001 ? 2 : 0)
