import Foundation
import Darwin

/// Datos del servidor accesibles desde cualquier hilo de forma segura.
final class SharedInfo: @unchecked Sendable {
    private let lock = NSLock()
    private var _port: Int
    private let device: String
    private let name: String
    private let appVersion: String

    init(port: Int, device: String, name: String, appVersion: String) {
        _port = port
        self.device = device
        self.name = name
        self.appVersion = appVersion
    }

    var port: Int {
        lock.lock()
        defer { lock.unlock() }
        return _port
    }

    func setPort(_ value: Int) {
        lock.lock()
        _port = value
        lock.unlock()
    }

    func response() -> InfoResponse {
        InfoResponse(
            app: "PasaFotos",
            version: appVersion,
            proto: 1,
            device: device,
            name: name,
            port: port,
            background: "foreground-only"
        )
    }
}

enum NetworkInfo {
    /// Direcciones IPv4 locales (Wi-Fi / Ethernet), sin loopback.
    static func localIPv4Addresses() -> [String] {
        var results: [String] = []
        var ifaddr: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&ifaddr) == 0, let first = ifaddr else { return [] }
        defer { freeifaddrs(ifaddr) }

        var pointer: UnsafeMutablePointer<ifaddrs>? = first
        while let current = pointer {
            defer { pointer = current.pointee.ifa_next }
            let flags = Int32(current.pointee.ifa_flags)
            guard (flags & IFF_UP) != 0, (flags & IFF_LOOPBACK) == 0 else { continue }
            guard let addr = current.pointee.ifa_addr else { continue }
            guard Int32(addr.pointee.sa_family) == AF_INET else { continue }

            let interfaceName = String(cString: current.pointee.ifa_name)
            // Evitar interfaces de túnel / VPN habituales (utun, ipsec, awdl, llw).
            if interfaceName.hasPrefix("utun") || interfaceName.hasPrefix("awdl") || interfaceName.hasPrefix("llw") || interfaceName.hasPrefix("ipsec") {
                continue
            }

            var host = [CChar](repeating: 0, count: Int(NI_MAXHOST))
            let status = host.withUnsafeMutableBufferPointer { buffer -> Int32 in
                guard let base = buffer.baseAddress else { return -1 }
                return getnameinfo(
                    addr,
                    socklen_t(addr.pointee.sa_len),
                    base,
                    socklen_t(buffer.count),
                    nil,
                    0,
                    NI_NUMERICHOST
                )
            }
            if status == 0 {
                let ip = String(cString: host)
                if !ip.isEmpty && !results.contains(ip) {
                    results.append(ip)
                }
            }
        }
        return results
    }
}
