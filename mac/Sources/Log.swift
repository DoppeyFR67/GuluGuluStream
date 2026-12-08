import Foundation

/// Small file logger: ~/Library/Logs/GuluGuluStream.log.
///
/// Disk use is capped: when the log passes 512 KB it becomes GuluGuluStream.old.log (replacing the
/// previous one), so the two files together never take more than about 1 MB, however long the app runs.
/// A message repeated back to back is written once, followed by a "(repeated N times)" line.
enum Log {
    static let maxBytes: UInt64 = 512 * 1024

    private static let queue = DispatchQueue(label: "gulugulustream.log")
    private static let directory: URL = {
        let dir = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Library/Logs")
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir
    }()
    static let url = directory.appendingPathComponent("GuluGuluStream.log")
    private static let oldURL = directory.appendingPathComponent("GuluGuluStream.old.log")
    private static let toTerminal = isatty(STDERR_FILENO) != 0
    private static let formatter: DateFormatter = {
        let f = DateFormatter()
        f.dateFormat = "yyyy-MM-dd HH:mm:ss.SSS"
        return f
    }()

    // Repeat suppression (log queue only).
    private static var lastMessage = ""
    private static var repeats = 0

    static func info(_ message: String) {
        let date = Date()
        queue.async {
            if message == lastMessage {
                repeats += 1
                return
            }
            if repeats > 0 {
                write("\(formatter.string(from: date)) (previous message repeated \(repeats) more times)\n")
            }
            lastMessage = message
            repeats = 0
            write("\(formatter.string(from: date)) \(message)\n")
        }
    }

    private static func write(_ line: String) {
        guard let data = line.data(using: .utf8) else { return }
        if toTerminal { FileHandle.standardError.write(data) }
        rotateIfNeeded()
        if let handle = try? FileHandle(forWritingTo: url) {
            handle.seekToEndOfFile()
            handle.write(data)
            try? handle.close()
        } else {
            try? data.write(to: url)
        }
    }

    private static func rotateIfNeeded() {
        guard let attrs = try? FileManager.default.attributesOfItem(atPath: url.path),
              let size = attrs[.size] as? NSNumber, size.uint64Value >= maxBytes else { return }
        try? FileManager.default.removeItem(at: oldURL)
        try? FileManager.default.moveItem(at: url, to: oldURL)
    }
}
