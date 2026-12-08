import AppKit
import CoreAudio
import ServiceManagement

final class AppDelegate: NSObject, NSApplicationDelegate, NSMenuDelegate {
    private var server: StreamServer!
    private let capture = SystemAudioCapture()
    private let packetizer = AudioPacketizer()
    private let micBuffer = MicBuffer()
    private lazy var micOutput = MicFeedOutput(buffer: micBuffer)
    private var micInUse = false
    private var micDriverInstalled = false
    private var lastCallbackCount: UInt64 = 0
    private var stalledCaptureSeconds = 0
    private let volumeSync = VolumeSync()
    private var statusItem: NSStatusItem!
    private var clients: [StreamServer.Client] = []
    /// Each receiver's speakers (keyed by client key), for the "Speakers on PC" submenu.
    private var pcSpeakers: [String: StreamServer.PCSpeakers] = [:]
    private var lastError: String?
    private var refreshTimer: Timer?
    private var silentSeconds = 0
    /// Capture is started/stopped on this queue: creating the tap can block while macOS shows its permission prompt.
    private let controlQueue = DispatchQueue(label: "gulugulustream.control")
    /// Main-thread mirror of `capture.isRunning`.
    private var captureRunning = false

    private let defaults = UserDefaults.standard
    private var streamingEnabled: Bool {
        get { defaults.object(forKey: "streamingEnabled") as? Bool ?? true }
        set { defaults.set(newValue, forKey: "streamingEnabled") }
    }
    private var muteLocal: Bool {
        get { defaults.object(forKey: "muteLocal") as? Bool ?? true }
        set { defaults.set(newValue, forKey: "muteLocal") }
    }
    /// The code PCs type to pair with this Mac (see Pairing.swift). Made on first launch.
    private var pairingCode: String {
        get { defaults.string(forKey: "pairingCode") ?? "" }
        set { defaults.set(newValue, forKey: "pairingCode") }
    }
    /// The last PC that tried to connect without knowing the pairing code.
    private var unpaired: (name: String, ip: String, time: TimeInterval)?

    func applicationDidFinishLaunching(_ notification: Notification) {
        let name = Host.current().localizedName ?? ProcessInfo.processInfo.hostName
        server = StreamServer(senderName: name)
        server.streamingEnabled = streamingEnabled
        let micBuffer = self.micBuffer
        server.onMicPacket = { seq, rate, channels, samples, frames in
            micBuffer.push(seq: seq, rate: rate, channels: channels, samples: samples, frames: frames)
        }
        server.onClientsChanged = { [weak self] clients in
            guard let self else { return }
            self.clients = clients
            self.pcSpeakers = self.pcSpeakers.filter { key, _ in clients.contains { $0.key == key } }
            self.updateCapture()
        }
        server.onSpeakers = { [weak self] key, list in
            guard let self, self.pcSpeakers[key] != list else { return }
            let old = self.pcSpeakers[key]
            self.pcSpeakers[key] = list
            if old?.chosen != list.chosen || old?.devices.count != list.devices.count {
                let pc = self.clients.first { $0.key == key }?.name ?? key
                Log.info("speakers on \(pc): \(Self.describe(list)) (\(list.devices.count) available)")
            }
        }

        if Pairing.normalize(pairingCode) == nil { pairingCode = Pairing.newCode() }
        server.setPairingCode(pairingCode)
        server.onUnpairedReceiver = { [weak self] name, ip in
            self?.unpaired = (name, ip, ProcessInfo.processInfo.systemUptime)
        }

        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        let menu = NSMenu()
        menu.delegate = self
        statusItem.menu = menu

        do {
            try server.start()
        } catch {
            lastError = "Network: \(error.localizedDescription)"
            Log.info("server start failed: \(error)")
        }

        // Volume sync: Mac slider -> PC while streaming; PC slider -> Mac.
        volumeSync.onLocalChange = { [weak self] value, muted in
            guard let self, self.streamingEnabled, !self.clients.isEmpty else { return }
            self.server.sendVolume(value, muted: muted)
        }
        server.onRemoteVolume = { [weak self] value, muted in
            guard let self, self.streamingEnabled else { return }
            self.volumeSync.applyRemote(scalar: value, muted: muted)
        }
        volumeSync.attachToDefaultOutput()
        SystemAudioCapture.observeDefaultOutputChanges { [weak self] in
            guard let self else { return }
            self.volumeSync.attachToDefaultOutput()
            guard self.captureRunning else { return }
            Log.info("default output changed, restarting capture")
            self.restartCapture()
        }

        // Once a second: refresh the icon and log a short status line while streaming.
        refreshTimer = Timer.scheduledTimer(withTimeInterval: 1, repeats: true) { [weak self] _ in self?.tick() }
        updateIcon()
        Log.info("GuluGuluStream started (macOS \(ProcessInfo.processInfo.operatingSystemVersionString)) from \(Bundle.main.bundlePath)")
        enableLoginItemOnFirstRun()
    }

    /// Opens at login by default: the first time the app runs from /Applications it registers
    /// itself as a login item. After that the "Open at Login" menu item is the user's choice.
    private func enableLoginItemOnFirstRun() {
        guard Bundle.main.bundlePath.hasPrefix("/Applications/"),
              !defaults.bool(forKey: "loginItemConfigured") else { return }
        do {
            try SMAppService.mainApp.register()
            defaults.set(true, forKey: "loginItemConfigured")
            Log.info("registered as login item (status \(SMAppService.mainApp.status.rawValue))")
        } catch {
            Log.info("login item registration failed: \(error.localizedDescription)")
        }
    }

    func applicationWillTerminate(_ notification: Notification) {
        micOutput.stop()
        controlQueue.sync { capture.stop() }
    }

    // MARK: - Capture lifecycle

    private func updateCapture() {
        let wanted = streamingEnabled && !clients.isEmpty
        let mute = muteLocal
        controlQueue.async { [self] in
            if wanted && !capture.isRunning {
                startCaptureOnControlQueue(muteLocal: mute)
            } else if !wanted && capture.isRunning {
                capture.stop()
            }
            publishCaptureState()
        }
        updateIcon()
    }

    /// Re-creates the tap (new mute setting or new default output device).
    private func restartCapture() {
        let mute = muteLocal
        controlQueue.async { [self] in
            if capture.isRunning { startCaptureOnControlQueue(muteLocal: mute) }
            publishCaptureState()
        }
    }

    private func startCaptureOnControlQueue(muteLocal: Bool) {
        let packetizer = self.packetizer
        let server = self.server!
        var error: String?
        do {
            try capture.start(muteLocal: muteLocal) { input, format in
                packetizer.process(input, format: format) { server.send($0) }
            }
        } catch let e {
            error = "Capture: \(e)"
            Log.info("capture start failed: \(e)")
        }
        DispatchQueue.main.async { [self] in
            lastError = error
            silentSeconds = 0
        }
    }

    private func publishCaptureState() {
        let running = capture.isRunning
        DispatchQueue.main.async { [self] in
            captureRunning = running
            updateIcon()
        }
    }

    private var tickCount = 0
    private var streamingSeconds = 0
    private var loggedSendErrors: UInt64 = 0
    private var lastErrorLogTick = -1000

    /// Once a second. While streaming, a status line goes to the log 10 s after capture starts,
    /// then every 30 minutes, plus at most once a minute when new send errors appear.
    private func tick() {
        tickCount += 1
        if captureRunning {
            streamingSeconds += 1
            silentSeconds = packetizer.recentPeak < 0.0001 ? silentSeconds + 1 : 0
            let errors = server.sendErrors
            let newErrors = errors != loggedSendErrors && tickCount - lastErrorLogTick >= 60
            if streamingSeconds == 10 || streamingSeconds % 1800 == 0 || newErrors {
                Log.info(String(format: "streaming to %d receiver(s): sent=%llu errors=%llu (last errno %d) peak=%.4f",
                                clients.count, server.packetsSent, errors, server.lastSendError, packetizer.recentPeak))
                if newErrors { lastErrorLogTick = tickCount }
                loggedSendErrors = errors
            }
            // Watchdog: if Core Audio restarted (or the tap died) the callbacks stop; rebuild the tap.
            let count = packetizer.callbackCount
            stalledCaptureSeconds = count == lastCallbackCount ? stalledCaptureSeconds + 1 : 0
            lastCallbackCount = count
            if stalledCaptureSeconds == 3 {
                Log.info("capture stalled, restarting it")
                restartCapture()
            }
        } else {
            streamingSeconds = 0
            stalledCaptureSeconds = 0
        }
        updateMic()
        updateIcon()
    }

    /// Once a second: is any app recording from "PC Microphone"? If so, ask the PC for its mic
    /// and play it into the feed device; otherwise stop both.
    private func updateMic() {
        micDriverInstalled = PCMicrophone.isInstalled
        let inUse = micDriverInstalled && PCMicrophone.isInUse()
        if inUse != micInUse {
            micInUse = inUse
            server.micWanted = inUse
            server.broadcastState()
            Log.info(inUse ? "PC Microphone opened by an app: requesting the PC's mic" : "PC Microphone no longer in use")
            if inUse {
                micBuffer.clear()
                startMicOutput()
            } else {
                micOutput.stop()
            }
        } else if micInUse && (!micOutput.isRunning || micOutput.isStalled()) {
            Log.info("mic feed not running, restarting it")
            startMicOutput()
        }
    }

    private func startMicOutput() {
        do { try micOutput.start() } catch { Log.info("mic feed start failed: \(error)") }
    }

    private func updateIcon() {
        guard let button = statusItem?.button else { return }
        let symbol: String
        if lastError != nil {
            symbol = "exclamationmark.triangle"
        } else if !streamingEnabled {
            symbol = "speaker.slash"
        } else if captureRunning {
            symbol = "hifispeaker.2.fill"
        } else {
            symbol = "hifispeaker.2"
        }
        if button.image?.accessibilityDescription != symbol {
            let image = NSImage(systemSymbolName: symbol, accessibilityDescription: symbol)
            image?.isTemplate = true
            button.image = image
        }
        button.toolTip = statusLine()
    }

    private func statusLine() -> String {
        if let lastError { return lastError }
        if !streamingEnabled { return "Paused — Mac audio plays locally" }
        if clients.isEmpty { return "Waiting for the Windows receiver…" }
        let names = clients.map { $0.name }.joined(separator: ", ")
        return "Streaming to \(names)"
    }

    // MARK: - Menu

    func menuNeedsUpdate(_ menu: NSMenu) {
        menu.removeAllItems()

        let title = NSMenuItem(title: "GuluGuluStream", action: nil, keyEquivalent: "")
        title.attributedTitle = NSAttributedString(string: "GuluGuluStream",
                                                   attributes: [.font: NSFont.boldSystemFont(ofSize: 13)])
        menu.addItem(title)
        menu.addItem(disabled(statusLine()))
        for client in clients {
            menu.addItem(disabled("    \(client.name)  (\(client.ip))"))
        }
        if let unpaired, ProcessInfo.processInfo.systemUptime - unpaired.time < 10,
           !clients.contains(where: { $0.ip == unpaired.ip }) {
            menu.addItem(disabled("\(unpaired.name) can't connect: not paired (use Pair a PC…)"))
        }
        if captureRunning {
            let peak = packetizer.recentPeak
            let level = peak < 0.0001 ? "silent" : String(format: "%.0f dB", 20 * log10(peak))
            menu.addItem(disabled("Signal: \(level)  ·  volume (synced with PC): \(volumeSync.description)"))
            if silentSeconds >= 5 {
                menu.addItem(disabled("No sound? Allow GuluGuluStream under System Audio Recording."))
            }
        }

        if !micDriverInstalled {
            menu.addItem(disabled("PC Microphone: driver not installed"))
        } else if !micInUse {
            menu.addItem(disabled("PC Microphone: not in use"))
        } else {
            let receiving = ProcessInfo.processInfo.systemUptime - micBuffer.lastPacketUptime < 1.5
            let peak = micBuffer.peak
            let level = peak < 0.0001 ? "silent" : String(format: "%.0f dB", 20 * log10(peak))
            menu.addItem(disabled(receiving ? "PC Microphone: in use, receiving (\(level))" : "PC Microphone: in use, waiting for the PC…"))
        }

        menu.addItem(.separator())
        for client in clients {
            guard let list = pcSpeakers[client.key] else { continue }
            let title = clients.count > 1 ? "Speakers on \(client.name)" : "Speakers on PC"
            let item = NSMenuItem(title: "\(title): \(Self.describe(list))", action: nil, keyEquivalent: "")
            item.submenu = speakersMenu(list, clientKey: client.key)
            menu.addItem(item)
        }
        menu.addItem(toggle("Stream to Windows", streamingEnabled, #selector(toggleStreaming)))
        menu.addItem(toggle("Mute Mac speakers while streaming", muteLocal, #selector(toggleMute)))
        menu.addItem(toggle("Open at Login", SMAppService.mainApp.status == .enabled, #selector(toggleLogin)))

        menu.addItem(.separator())
        let pair = NSMenuItem(title: "Pair a PC…", action: #selector(showPairing), keyEquivalent: "")
        pair.target = self
        menu.addItem(pair)
        let permission = NSMenuItem(title: "Audio Recording Permission…", action: #selector(openPermissions), keyEquivalent: "")
        permission.target = self
        menu.addItem(permission)
        let log = NSMenuItem(title: "Show Log", action: #selector(showLog), keyEquivalent: "")
        log.target = self
        menu.addItem(log)
        let quit = NSMenuItem(title: "Quit GuluGuluStream", action: #selector(quit), keyEquivalent: "q")
        quit.target = self
        menu.addItem(quit)
    }

    /// "Windows default (Realtek …)", the chosen device, or "X (not connected)".
    private static func describe(_ list: StreamServer.PCSpeakers) -> String {
        switch list.chosen {
        case .some(-1):
            if let p = list.playing { return "Windows default (\(list.devices[p]))" }
            return "Windows default"
        case let i?:
            return list.devices[i]
        case nil:
            return "\(list.missingName ?? "chosen speakers") (not connected)"
        }
    }

    private func speakersMenu(_ list: StreamServer.PCSpeakers, clientKey: String) -> NSMenu {
        let menu = NSMenu()
        let defaultTitle = list.chosen == -1 && list.playing != nil
            ? "Windows default (\(list.devices[list.playing!]))" : "Windows default"
        let def = NSMenuItem(title: defaultTitle, action: #selector(chooseSpeakers(_:)), keyEquivalent: "")
        def.target = self
        def.representedObject = [clientKey, ""]
        def.state = list.chosen == -1 ? .on : .off
        menu.addItem(def)
        menu.addItem(.separator())
        for (index, name) in list.devices.enumerated() {
            let item = NSMenuItem(title: name, action: #selector(chooseSpeakers(_:)), keyEquivalent: "")
            item.target = self
            item.representedObject = [clientKey, name]
            item.state = list.chosen == index ? .on : .off
            menu.addItem(item)
        }
        if list.chosen == nil {
            let missing = disabled("\(list.missingName ?? "Chosen speakers") (not connected, using the default)")
            missing.state = .on
            menu.addItem(missing)
        }
        return menu
    }

    @objc private func chooseSpeakers(_ sender: NSMenuItem) {
        guard let pair = sender.representedObject as? [String], pair.count == 2 else { return }
        Log.info("asked the PC to play on: \(pair[1].isEmpty ? "Windows default" : pair[1])")
        server.chooseSpeakers(pair[1], clientKey: pair[0])
    }

    private func disabled(_ text: String) -> NSMenuItem {
        let item = NSMenuItem(title: text, action: nil, keyEquivalent: "")
        item.isEnabled = false
        return item
    }

    private func toggle(_ text: String, _ on: Bool, _ action: Selector) -> NSMenuItem {
        let item = NSMenuItem(title: text, action: action, keyEquivalent: "")
        item.target = self
        item.state = on ? .on : .off
        return item
    }

    @objc private func toggleStreaming() {
        streamingEnabled.toggle()
        server.streamingEnabled = streamingEnabled
        server.broadcastState()
        Log.info("streaming \(streamingEnabled ? "enabled" : "paused")")
        updateCapture()
    }

    @objc private func toggleMute() {
        muteLocal.toggle()
        Log.info("mute local speakers: \(muteLocal)")
        restartCapture()
    }

    @objc private func toggleLogin() {
        do {
            if SMAppService.mainApp.status == .enabled {
                try SMAppService.mainApp.unregister()
            } else {
                try SMAppService.mainApp.register()
            }
        } catch {
            let alert = NSAlert()
            alert.messageText = "Couldn't change Open at Login"
            alert.informativeText = "\(error.localizedDescription)\n\nMove GuluGuluStream to the Applications folder and try again, or add it under System Settings → General → Login Items."
            NSApp.activate(ignoringOtherApps: true)
            alert.runModal()
        }
    }

    @objc private func openPermissions() {
        let urls = [
            "x-apple.systempreferences:com.apple.preference.security?Privacy_AudioCapture",
            "x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture",
        ]
        for string in urls {
            if let url = URL(string: string), NSWorkspace.shared.open(url) { return }
        }
    }

    @objc private func showPairing() {
        let code = Pairing.format(pairingCode)
        let alert = NSAlert()
        alert.messageText = "Pair a PC"
        alert.informativeText = "On the PC, click the GuluGuluStream icon in the notification area, choose Pair with Mac…, "
            + "and type this code. You only need to do this once per PC. Keep the code to yourself: "
            + "anyone with it could listen to your Mac's audio and your PC's microphone on your network."
        let field = NSTextField(labelWithString: code)
        field.font = .monospacedSystemFont(ofSize: 22, weight: .semibold)
        field.isSelectable = true
        field.alignment = .center
        field.frame = NSRect(x: 0, y: 0, width: 320, height: 34)
        alert.accessoryView = field
        alert.addButton(withTitle: "Done")
        alert.addButton(withTitle: "Copy Code")
        alert.addButton(withTitle: "New Code…")
        NSApp.activate(ignoringOtherApps: true)
        switch alert.runModal() {
        case .alertSecondButtonReturn:
            NSPasteboard.general.clearContents()
            NSPasteboard.general.setString(code, forType: .string)
        case .alertThirdButtonReturn:
            confirmNewPairingCode()
        default:
            break
        }
    }

    private func confirmNewPairingCode() {
        let alert = NSAlert()
        alert.messageText = "Make a new pairing code?"
        alert.informativeText = "Every PC paired with the current code disconnects until you type the new code on it. "
            + "Do this if someone you don't trust has seen the code."
        alert.addButton(withTitle: "New Code")
        alert.addButton(withTitle: "Cancel")
        guard alert.runModal() == .alertFirstButtonReturn else { return }
        pairingCode = Pairing.newCode()
        server.setPairingCode(pairingCode)
        Log.info("made a new pairing code; PCs must be paired again")
        showPairing()
    }

    @objc private func showLog() {
        NSWorkspace.shared.open(Log.url)
    }

    @objc private func quit() {
        NSApp.terminate(nil)
    }
}
