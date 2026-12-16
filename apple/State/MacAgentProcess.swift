#if os(macOS)
    import Darwin
    import Foundation

    @MainActor
    final class MacAgentProcess {
        enum Failure: Error { case busy, invalidPath, io, outputLimit, stopTimedOut }

        private var child: Process?
        private var running = false
        private var stopDeadline: ContinuousClock.Instant?

        func waitForExit() async {
            while child?.isRunning == true { await Self.waitForIO(-1, -1) }
        }

        func stop() {
            guard let child, stopDeadline == nil else { return }
            stopDeadline = .now + .seconds(5)
            child.terminate()
        }

        func run(executable: URL, directory: URL, arguments: [String], input: String,
                 onLine: @escaping @MainActor (String) -> Void) async throws -> Int32
        {
            try Task.checkCancellation()
            guard !running, child?.isRunning != true else { throw Failure.busy }
            let bin = executable.deletingLastPathComponent().path
            guard executable.isFileURL, directory.isFileURL, bin.hasPrefix("/"), !bin.contains(":"),
                  !executable.path.contains("\0"), !directory.path.contains("\0"),
                  !arguments.contains(where: { $0.contains("\0") }) else { throw Failure.invalidPath }

            let process = Process()
            process.executableURL = executable
            process.currentDirectoryURL = directory
            process.arguments = arguments
            // A GUI launch has a minimal PATH. Never forward app credentials or
            // search a project folder for an executable by way of an empty entry.
            process.environment = [
                "PATH": "\(bin):/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin",
                "HOME": FileManager.default.homeDirectoryForCurrentUser.path,
                "USER": NSUserName(), "LANG": "en_US.UTF-8", "TERM": "dumb",
                "AGENT_BRIDGE_SESSION": "launched",
            ]
            let stdin = Pipe(), stdout = Pipe()
            process.standardInput = stdin
            process.standardOutput = stdout
            process.standardError = FileHandle.nullDevice
            var writer: FileHandle? = stdin.fileHandleForWriting
            var reader: FileHandle? = stdout.fileHandleForReading
            defer {
                try? writer?.close()
                try? reader?.close()
            }
            // A CLI can exit without reading the prompt. Suppress SIGPIPE only
            // on this descriptor, leaving the rest of the app unchanged.
            let writeFD = stdin.fileHandleForWriting.fileDescriptor
            guard fcntl(writeFD, F_SETNOSIGPIPE, 1) == 0, fcntl(writeFD, F_SETFL, O_NONBLOCK) == 0,
                  fcntl(stdout.fileHandleForReading.fileDescriptor, F_SETFL, O_NONBLOCK) == 0 else { throw Failure.io }

            try process.run()
            running = true
            child = process
            stopDeadline = nil
            defer {
                running = false
                // Keep ownership if a child ignored SIGTERM. Never signal a
                // saved PID, which could now identify an unrelated session.
                if process.isRunning {
                    process.terminate()
                } else {
                    child = nil
                }
            }

            var prompt = Data(input.utf8)
            var buffer = [UInt8](repeating: 0, count: 16384)
            var pending = Data()
            var budget = 32 * 1024 * 1024
            let lineLimit = 1024 * 1024
            while true {
                if Task.isCancelled { stop() }
                let alive = process.isRunning
                if !alive, stopDeadline != nil { break }
                if let stopDeadline, alive, ContinuousClock.now >= stopDeadline { throw Failure.stopTimedOut }
                if !alive || prompt.isEmpty || stopDeadline != nil {
                    try? writer?.close()
                    writer = nil
                }
                if alive {
                    await Self.waitForIO(reader?.fileDescriptor ?? -1, writer?.fileDescriptor ?? -1)
                }
                if let pipe = writer, stopDeadline == nil, !Task.isCancelled {
                    let count = prompt.withUnsafeBytes { Darwin.write(pipe.fileDescriptor, $0.baseAddress, $0.count) }
                    if count > 0 {
                        prompt.removeFirst(count)
                    } else if errno == EPIPE {
                        try? pipe.close()
                        writer = nil
                    } else if errno != EAGAIN, errno != EINTR { throw Failure.io }
                }

                guard let pipe = reader else {
                    if !alive { break }
                    continue
                }
                let count = Darwin.read(pipe.fileDescriptor, &buffer, buffer.count)
                if count <= 0 {
                    if count == 0 {
                        try? pipe.close()
                        reader = nil
                    } else if errno == EINTR {
                        continue
                    } else if errno != EAGAIN { throw Failure.io }
                    // A descendant may hold stdout open after the CLI exits.
                    // Drain the CLI's buffered bytes without waiting for it.
                    if !alive { break }
                    continue
                }
                if stopDeadline != nil || Task.isCancelled { continue }
                budget -= count
                guard budget >= 0 else { throw Failure.outputLimit }
                pending.append(contentsOf: buffer.prefix(count))
                while let newline = pending.firstIndex(of: 10) {
                    let line = pending[..<newline]
                    guard line.count <= lineLimit else { throw Failure.outputLimit }
                    onLine(String(decoding: line.last == 13 ? line.dropLast() : line, as: UTF8.self))
                    pending.removeFirst(line.count + 1)
                    if stopDeadline != nil { break }
                }
                guard pending.count <= lineLimit else { throw Failure.outputLimit }
            }
            guard stopDeadline == nil, !Task.isCancelled else { throw CancellationError() }
            if !prompt.isEmpty, process.terminationStatus == 0 { throw Failure.io }
            if !pending.isEmpty { onLine(String(decoding: pending, as: UTF8.self)) }
            return process.terminationStatus
        }

        /// Read and write concurrently so a full stdout pipe can't stall a
        /// large prompt. The timeout also checks cancellation for a silent CLI.
        private static func waitForIO(_ input: Int32, _ output: Int32) async {
            await withCheckedContinuation { continuation in
                DispatchQueue.global(qos: .userInitiated).async {
                    var descriptors = [
                        pollfd(fd: input, events: Int16(POLLIN), revents: 0),
                        pollfd(fd: output, events: Int16(POLLOUT), revents: 0),
                    ]
                    _ = Darwin.poll(&descriptors, 2, 100)
                    continuation.resume()
                }
            }
        }
    }
#endif
