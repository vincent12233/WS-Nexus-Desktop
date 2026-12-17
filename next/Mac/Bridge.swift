import Darwin
import Foundation

// Exactly one outstanding line on each pipe. All potentially blocking work stays off AppKit.
final class Bridge {
    private let queue = DispatchQueue(label: "WSNexus.Bridge", qos: .userInitiated,
                                      autoreleaseFrequency: .workItem)
    private let process = Process()
    private let input = Pipe()
    private let output = Pipe()
    private var started = false

    init(executable: URL) {
        process.executableURL = executable
        process.standardInput = input
        process.standardOutput = output
        process.standardError = FileHandle.nullDevice
    }

    func send(_ message: [String: Any], reply: @escaping @MainActor (String?) -> Void) {
        queue.async { [self] in
            let result = try? exchange(message)
            DispatchQueue.main.async { reply(result) }
        }
    }

    private func exchange(_ message: [String: Any]) throws -> String {
        if !started {
            try process.run()
            started = true
            _ = fcntl(input.fileHandleForWriting.fileDescriptor, F_SETNOSIGPIPE, 1)
        }
        var data = try JSONSerialization.data(withJSONObject: message, options: .withoutEscapingSlashes)
        data.append(10)
        try input.fileHandleForWriting.write(contentsOf: data)

        // One reply can be many megabytes. A short read is not the end of a JSON record.
        let fd = output.fileHandleForReading.fileDescriptor
        var bytes = [UInt8](repeating: 0, count: 65536)
        var line = Data()
        while true {
            let n = bytes.withUnsafeMutableBytes { Darwin.read(fd, $0.baseAddress, $0.count) }
            if n < 0 && errno == EINTR { continue }
            guard n > 0 else { throw CocoaError(.fileReadUnknown) }
            line.append(contentsOf: bytes.prefix(n))
            if bytes[n-1] == 10 { break }
        }
        guard let json = String(data: line, encoding: .utf8) else { throw CocoaError(.fileReadCorruptFile) }
        return json
    }

    func finish(_ completion: @escaping @MainActor () -> Void) {
        queue.async { [self] in
            try? input.fileHandleForWriting.close()
            if started { process.waitUntilExit() }
            try? output.fileHandleForReading.close()
            DispatchQueue.main.async { completion() }
        }
    }
}
