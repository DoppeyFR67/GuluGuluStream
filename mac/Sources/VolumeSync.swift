import Foundation
import CoreAudio
import AudioToolbox

/// Keeps the Mac's volume slider (menu bar / Control Center / volume keys) and the PC's volume
/// slider in step, in both directions. Audio is streamed at full level; the PC's own volume
/// control does the attenuation, so "Mac at max" means "PC at max".
///
/// The value exchanged is the slider position (0...1, the Mac's "virtual main volume" and
/// Windows' "master volume level scalar") plus mute.
final class VolumeSync {
    /// The user changed the Mac's volume: send it to the PC. Called on main.
    var onLocalChange: ((Float, Bool) -> Void)?

    private(set) var scalar: Float?
    private(set) var muted = false
    private var device = AudioObjectID(kAudioObjectUnknown)
    private var observed = Set<AudioObjectID>()
    // Echo suppression: changes that just came from the PC are not sent back.
    private var remoteScalar: Float = -1
    private var remoteMuted = false
    private var remoteUptime: TimeInterval = 0

    var description: String {
        guard let scalar else { return "no volume control" }
        return muted ? "muted" : "\(Int((scalar * 100).rounded()))%"
    }

    func attachToDefaultOutput() {
        device = (try? SystemAudioCapture.defaultOutputDevice()) ?? AudioObjectID(kAudioObjectUnknown)
        if device != kAudioObjectUnknown && !observed.contains(device) {
            observed.insert(device)
            let watched = device
            for selector in [kAudioDevicePropertyVolumeScalar, kAudioDevicePropertyMute] {
                for element in [kAudioObjectPropertyElementMain, 1, 2] {
                    var address = AudioObjectPropertyAddress(mSelector: selector, mScope: kAudioDevicePropertyScopeOutput,
                                                             mElement: element)
                    if AudioObjectHasProperty(watched, &address) {
                        AudioObjectAddPropertyListenerBlock(watched, &address, DispatchQueue.main) { [weak self] _, _ in
                            guard let self, self.device == watched else { return }
                            self.refresh()
                        }
                    }
                }
            }
        }
        scalar = readScalar()
        muted = readMute()
        Log.info("volume sync on \(SystemAudioCapture.deviceName(device)): \(description)")
    }

    /// The Mac's volume changed (listener): forward real user changes to the PC.
    private func refresh() {
        guard let newScalar = readScalar() else { scalar = nil; return }
        let newMuted = readMute()
        let changed = scalar == nil || abs(newScalar - scalar!) > 0.001 || newMuted != muted
        scalar = newScalar
        muted = newMuted
        guard changed else { return }
        let isEcho = ProcessInfo.processInfo.systemUptime - remoteUptime < 0.5
            && abs(newScalar - remoteScalar) < 0.03 && newMuted == remoteMuted
        if !isEcho { onLocalChange?(newScalar, newMuted) }
    }

    /// The PC's volume changed: move the Mac's slider to match.
    func applyRemote(scalar newScalar: Float, muted newMuted: Bool) {
        guard device != kAudioObjectUnknown, readScalar() != nil else { return }
        remoteScalar = newScalar
        remoteMuted = newMuted
        remoteUptime = ProcessInfo.processInfo.systemUptime
        var value = min(1, max(0, newScalar))
        var address = AudioObjectPropertyAddress(mSelector: kAudioHardwareServiceDeviceProperty_VirtualMainVolume,
                                                 mScope: kAudioDevicePropertyScopeOutput, mElement: kAudioObjectPropertyElementMain)
        AudioObjectSetPropertyData(device, &address, 0, nil, UInt32(MemoryLayout<Float32>.size), &value)
        for element in [kAudioObjectPropertyElementMain, 1, 2] {
            var muteAddress = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyMute,
                                                         mScope: kAudioDevicePropertyScopeOutput, mElement: element)
            var settable: DarwinBoolean = false
            guard AudioObjectHasProperty(device, &muteAddress),
                  AudioObjectIsPropertySettable(device, &muteAddress, &settable) == noErr, settable.boolValue else { continue }
            var mute: UInt32 = newMuted ? 1 : 0
            AudioObjectSetPropertyData(device, &muteAddress, 0, nil, UInt32(MemoryLayout<UInt32>.size), &mute)
            if element == kAudioObjectPropertyElementMain { break }
        }
        scalar = value
        muted = newMuted
    }

    private func readScalar() -> Float? {
        var address = AudioObjectPropertyAddress(mSelector: kAudioHardwareServiceDeviceProperty_VirtualMainVolume,
                                                 mScope: kAudioDevicePropertyScopeOutput, mElement: kAudioObjectPropertyElementMain)
        guard device != kAudioObjectUnknown, AudioObjectHasProperty(device, &address) else { return nil }
        var value: Float32 = 0
        var size = UInt32(MemoryLayout<Float32>.size)
        guard AudioObjectGetPropertyData(device, &address, 0, nil, &size, &value) == noErr else { return nil }
        return value
    }

    private func readMute() -> Bool {
        for element in [kAudioObjectPropertyElementMain, 1] {
            var address = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyMute,
                                                     mScope: kAudioDevicePropertyScopeOutput, mElement: element)
            guard AudioObjectHasProperty(device, &address) else { continue }
            var value: UInt32 = 0
            var size = UInt32(MemoryLayout<UInt32>.size)
            if AudioObjectGetPropertyData(device, &address, 0, nil, &size, &value) == noErr { return value != 0 }
        }
        return false
    }
}
