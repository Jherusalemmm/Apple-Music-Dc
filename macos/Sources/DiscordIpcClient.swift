import Darwin
import Foundation

final class DiscordIpcClient {
    private static let clientId = "1582104036545396788"

    private static let opHandshake: UInt32 = 0
    private static let opFrame: UInt32 = 1
    private static let opClose: UInt32 = 2
    private static let opPing: UInt32 = 3
    private static let opPong: UInt32 = 4

    private let rpcQueue = DispatchQueue(label: "com.jherusalemmm.applemusicdc.rpc")
    private let ioLock = NSLock()
    private let fdLock = NSLock()
    private var sockFd: Int32 = -1
    private var rawShutdownFd: Int32 = -1
    private var _lastStatus: String = "Bağlı değil"

    var lastStatus: String {
        ioLock.lock()
        defer { ioLock.unlock() }
        return _lastStatus
    }

    var isConnected: Bool {
        ioLock.lock()
        defer { ioLock.unlock() }
        return sockFd >= 0
    }

    func connect() -> Bool {
        ioLock.lock()
        defer { ioLock.unlock() }

        if sockFd >= 0 {
            return true
        }

        var connectedFd: Int32 = -1
        for path in Self.availableSocketPaths() {
            if let fd = Self.openUnixSocket(path: path) {
                connectedFd = fd
                break
            }
        }

        guard connectedFd >= 0 else {
            _lastStatus = "Discord bekleniyor"
            return false
        }

        sockFd = connectedFd
        fdLock.lock()
        rawShutdownFd = connectedFd
        fdLock.unlock()

        Self.setReceiveTimeout(fd: connectedFd, seconds: 3)

        let handshake: [String: Any] = ["v": 1, "client_id": Self.clientId]
        guard writeFrameLocked(fd: connectedFd, opcode: Self.opHandshake, payload: handshake),
              let frame = Self.readFrame(fd: connectedFd),
              frame.opcode != Self.opClose else {
            _lastStatus = "Bağlantı reddedildi"
            disconnectLocked()
            return false
        }

        Self.setReceiveTimeout(fd: connectedFd, seconds: 0)

        if let username = Self.extractUsername(jsonData: frame.payload) {
            _lastStatus = "Bağlandı (\(username))"
        } else {
            _lastStatus = "Discord'a bağlandı"
        }

        let activeFd = connectedFd
        DispatchQueue.global(qos: .utility).async { [weak self] in
            self?.backgroundReadLoop(fd: activeFd)
        }

        return true
    }

    func setListeningActivity(track: TrackInfo) -> Bool {
        let details = Self.clampDiscordText(track.title, fallback: "Bilinmeyen Şarkı")
        let stateRaw = track.artist.isEmpty ? (track.album.isEmpty ? "Apple Music" : track.album) : track.artist
        let state = Self.clampDiscordText(stateRaw, fallback: "Apple Music")

        var activity: [String: Any] = [
            "type": 2,
            "details": details,
            "state": state
        ]

        if track.duration > 0 {
            let now = Date().timeIntervalSince1970
            let pos = track.estimatedPosition
            let start = Int64((now - pos).rounded())
            let end = Int64((now - pos + track.duration).rounded())
            activity["timestamps"] = [
                "start": NSNumber(value: start),
                "end": NSNumber(value: end)
            ]
        }

        if let art = track.artworkUrl, !art.isEmpty {
            let largeText = Self.clampDiscordText(
                track.album.isEmpty ? track.title : track.album,
                fallback: "Apple Music"
            )
            activity["assets"] = [
                "large_image": art,
                "large_text": largeText
            ]
        }

        let payload: [String: Any] = [
            "cmd": "SET_ACTIVITY",
            "args": [
                "pid": Int(ProcessInfo.processInfo.processIdentifier),
                "activity": activity
            ],
            "nonce": UUID().uuidString
        ]

        return sendFrameSafe(opcode: Self.opFrame, payload: payload)
    }

    func clearActivity() -> Bool {
        let payload: [String: Any] = [
            "cmd": "SET_ACTIVITY",
            "args": [
                "pid": Int(ProcessInfo.processInfo.processIdentifier),
                "activity": NSNull()
            ],
            "nonce": UUID().uuidString
        ]
        return sendFrameSafe(opcode: Self.opFrame, payload: payload)
    }

    func connectAsync() async -> Bool {
        await withCheckedContinuation { continuation in
            rpcQueue.async {
                continuation.resume(returning: self.connect())
            }
        }
    }

    func setListeningActivityAsync(track: TrackInfo) async -> Bool {
        await withCheckedContinuation { continuation in
            rpcQueue.async {
                continuation.resume(returning: self.setListeningActivity(track: track))
            }
        }
    }

    func clearActivityAsync() async -> Bool {
        await withCheckedContinuation { continuation in
            rpcQueue.async {
                continuation.resume(returning: self.clearActivity())
            }
        }
    }

    func disconnect() {
        abortActiveConnection()
        ioLock.lock()
        _lastStatus = "Bağlantı kesildi"
        ioLock.unlock()
    }

    func shutdown(timeoutSeconds: TimeInterval = 1.0) {
        let done = DispatchSemaphore(value: 0)
        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            guard let self else {
                done.signal()
                return
            }
            if self.isConnected {
                _ = self.clearActivity()
            }
            self.disconnect()
            done.signal()
        }

        if done.wait(timeout: .now() + timeoutSeconds) == .timedOut {
            forceShutdownSocket()
        }
    }

    private func forceShutdownSocket() {
        fdLock.lock()
        if rawShutdownFd >= 0 {
            _ = Darwin.shutdown(rawShutdownFd, SHUT_RDWR)
        }
        fdLock.unlock()
    }

    private func abortActiveConnection() {
        forceShutdownSocket()
        ioLock.lock()
        disconnectLocked()
        ioLock.unlock()
    }

    private func sendFrameSafe(opcode: UInt32, payload: [String: Any]) -> Bool {
        ioLock.lock()
        defer { ioLock.unlock() }

        guard sockFd >= 0 else { return false }
        if writeFrameLocked(fd: sockFd, opcode: opcode, payload: payload) {
            return true
        }

        disconnectLocked()
        _lastStatus = "Bağlantı koptu"
        return false
    }

    private func writeFrameLocked(fd: Int32, opcode: UInt32, payload: [String: Any]) -> Bool {
        guard let jsonData = try? JSONSerialization.data(withJSONObject: payload) else {
            return false
        }

        var header = Data(capacity: 8)
        var opLE = opcode.littleEndian
        var lenLE = UInt32(jsonData.count).littleEndian
        withUnsafeBytes(of: &opLE) { header.append(contentsOf: $0) }
        withUnsafeBytes(of: &lenLE) { header.append(contentsOf: $0) }

        var packet = Data(capacity: 8 + jsonData.count)
        packet.append(header)
        packet.append(jsonData)

        return Self.writeExact(fd: fd, data: packet)
    }

    private func backgroundReadLoop(fd: Int32) {
        while true {
            guard let frame = Self.readFrame(fd: fd), frame.opcode != Self.opClose else {
                ioLock.lock()
                if sockFd == fd {
                    disconnectLocked()
                    _lastStatus = "Discord kapandı"
                }
                ioLock.unlock()
                break
            }

            if frame.opcode == Self.opPing {
                _ = sendFrameSafe(opcode: Self.opPong, payload: [:])
            } else if frame.opcode == Self.opFrame {
                captureErrorIfPresent(jsonData: frame.payload)
            }
        }
    }

    private func captureErrorIfPresent(jsonData: Data) {
        guard let root = try? JSONSerialization.jsonObject(with: jsonData) as? [String: Any],
              let evt = root["evt"] as? String,
              evt.caseInsensitiveCompare("ERROR") == .orderedSame,
              let data = root["data"] as? [String: Any],
              let message = data["message"] as? String else {
            return
        }
        ioLock.lock()
        _lastStatus = "Discord: \(message)"
        ioLock.unlock()
    }

    private func disconnectLocked() {
        fdLock.lock()
        rawShutdownFd = -1
        fdLock.unlock()
        if sockFd >= 0 {
            _ = Darwin.shutdown(sockFd, SHUT_RDWR)
            _ = Darwin.close(sockFd)
            sockFd = -1
        }
    }

    private static func availableSocketPaths() -> [String] {
        let env = ProcessInfo.processInfo.environment
        let rawDirs: [String?] = [
            env["XDG_RUNTIME_DIR"],
            env["TMPDIR"],
            NSTemporaryDirectory(),
            "/tmp"
        ]

        var seen = Set<String>()
        var dirs: [String] = []
        for candidate in rawDirs {
            guard let dir = candidate, !dir.isEmpty else { continue }
            let clean = URL(fileURLWithPath: dir).standardized.path
            if seen.insert(clean).inserted {
                dirs.append(clean)
            }
        }

        var paths: [String] = []
        let fm = FileManager.default
        for dir in dirs {
            for i in 0..<10 {
                let sockPath = URL(fileURLWithPath: dir).appendingPathComponent("discord-ipc-\(i)").path
                if fm.fileExists(atPath: sockPath) {
                    paths.append(sockPath)
                }
            }
        }
        return paths
    }

    private static func openUnixSocket(path: String) -> Int32? {
        let fd = Darwin.socket(AF_UNIX, SOCK_STREAM, 0)
        guard fd >= 0 else { return nil }

        var one: Int32 = 1
        _ = Darwin.setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &one, socklen_t(MemoryLayout<Int32>.size))

        var sndTimeout = timeval(tv_sec: 3, tv_usec: 0)
        _ = Darwin.setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &sndTimeout, socklen_t(MemoryLayout<timeval>.size))

        var addr = sockaddr_un()
        addr.sun_family = sa_family_t(AF_UNIX)
        let pathBytes = Array(path.utf8CString)
        let maxLen = MemoryLayout.size(ofValue: addr.sun_path)
        guard pathBytes.count <= maxLen else {
            _ = Darwin.close(fd)
            return nil
        }

        addr.sun_len = UInt8(min(255, MemoryLayout<UInt8>.size + MemoryLayout<sa_family_t>.size + pathBytes.count))
        withUnsafeMutablePointer(to: &addr.sun_path) { ptr in
            ptr.withMemoryRebound(to: CChar.self, capacity: maxLen) { dest in
                _ = pathBytes.withUnsafeBufferPointer { src in
                    memcpy(dest, src.baseAddress!, src.count)
                }
            }
        }

        let addrLen = socklen_t(MemoryLayout<sockaddr_un>.size)
        let rc = withUnsafePointer(to: &addr) { ptr in
            ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { sockPtr in
                Darwin.connect(fd, sockPtr, addrLen)
            }
        }

        guard rc == 0 else {
            _ = Darwin.close(fd)
            return nil
        }

        return fd
    }

    private static func setReceiveTimeout(fd: Int32, seconds: Int) {
        var tv = timeval(tv_sec: seconds, tv_usec: 0)
        _ = Darwin.setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
    }

    private static func writeExact(fd: Int32, data: Data) -> Bool {
        data.withUnsafeBytes { rawBuf in
            guard let base = rawBuf.baseAddress else { return true }
            var offset = 0
            while offset < data.count {
                let written = Darwin.write(fd, base.advanced(by: offset), data.count - offset)
                if written < 0 {
                    if errno == EINTR { continue }
                    return false
                }
                if written == 0 { return false }
                offset += written
            }
            return true
        }
    }

    private static func readExact(fd: Int32, count: Int) -> Data? {
        guard count > 0 else { return Data() }
        var buffer = Data(count: count)
        let ok = buffer.withUnsafeMutableBytes { rawBuf -> Bool in
            guard let base = rawBuf.baseAddress else { return false }
            var offset = 0
            while offset < count {
                let n = Darwin.read(fd, base.advanced(by: offset), count - offset)
                if n < 0 {
                    if errno == EINTR { continue }
                    return false
                }
                if n == 0 { return false }
                offset += n
            }
            return true
        }
        return ok ? buffer : nil
    }

    private static func readFrame(fd: Int32) -> (opcode: UInt32, payload: Data)? {
        guard let header = readExact(fd: fd, count: 8) else { return nil }
        let opcode = header.withUnsafeBytes { ptr -> UInt32 in
            UInt32(littleEndian: ptr.loadUnaligned(fromByteOffset: 0, as: UInt32.self))
        }
        let length = header.withUnsafeBytes { ptr -> UInt32 in
            UInt32(littleEndian: ptr.loadUnaligned(fromByteOffset: 4, as: UInt32.self))
        }
        guard length <= 1_048_576 else { return nil }
        guard let body = readExact(fd: fd, count: Int(length)) else { return nil }
        return (opcode, body)
    }

    private static func extractUsername(jsonData: Data) -> String? {
        guard let root = try? JSONSerialization.jsonObject(with: jsonData) as? [String: Any],
              let data = root["data"] as? [String: Any],
              let user = data["user"] as? [String: Any] else {
            return nil
        }
        if let globalName = (user["global_name"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines),
           !globalName.isEmpty {
            return globalName
        }
        if let username = (user["username"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines),
           !username.isEmpty {
            return username
        }
        return nil
    }

    private static func clampDiscordText(_ value: String, fallback: String) -> String {
        var text = value.trimmingCharacters(in: .whitespacesAndNewlines)
        if text.isEmpty { text = fallback }
        if text.count == 1 { text += " " }
        if text.count > 128 {
            text = String(text.prefix(127)) + "…"
        }
        return text
    }
}
