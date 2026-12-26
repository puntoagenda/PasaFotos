import Foundation
import SwiftUI
import UIKit
import Photos
import Network

@MainActor
final class AppModel: ObservableObject {
    enum ServerState: Equatable {
        case stopped
        case starting
        case running(port: Int)
        case failed(String)
    }

    @Published private(set) var state: ServerState = .stopped
    @Published private(set) var addresses: [String] = []
    @Published private(set) var photoStatus: PHAuthorizationStatus = PHPhotoLibrary.authorizationStatus(for: .readWrite)
    @Published private(set) var logs: [String] = []
    @Published private(set) var currentPort: Int = 0
    @Published var backgroundNote: String = ""

    private let sharedInfo: SharedInfo
    private var server: HTTPServer?
    private let basePort: UInt16 = 8765
    private let maxPortAttempts: UInt16 = 12
    private var attempt: UInt16 = 0
    private var backgroundTask: UIBackgroundTaskIdentifier = .invalid
    private let serviceName: String
    private let displayName: String

    init() {
        let device = "\(UIDevice.current.model) (iOS \(UIDevice.current.systemVersion))"
        let rawName = UIDevice.current.name
        let name = rawName.isEmpty ? "iPhone" : rawName
        displayName = name
        serviceName = Self.makeServiceName(from: name)
        sharedInfo = SharedInfo(port: Int(basePort), device: device, name: name, appVersion: "1.0.0")
    }

    /// Nombre Bonjour único y seguro (ASCII, sin espacios).
    private static func makeServiceName(from rawName: String) -> String {
        var suffix = KeyValueStore.serviceSuffix
        if suffix.isEmpty {
            suffix = String(UUID().uuidString.prefix(4))
            KeyValueStore.serviceSuffix = suffix
        }
        let allowed = CharacterSet(charactersIn: "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789")
        let cleaned = rawName.unicodeScalars.filter { allowed.contains($0) }.map(String.init).joined()
        let base = cleaned.isEmpty ? "iPhone" : String(cleaned.prefix(20))
        return "PasaFotos-\(base)-\(suffix)"
    }

    var wifiURLs: [String] {
        let port = currentPort > 0 ? currentPort : Int(basePort)
        return addresses.map { "http://\($0):\(port)" }
    }

    // MARK: - Registro

    private func appendLog(_ message: String) {
        let formatter = DateFormatter()
        formatter.dateFormat = "HH:mm:ss"
        let line = "\(formatter.string(from: Date()))  \(message)"
        logs.insert(line, at: 0)
        if logs.count > 30 {
            logs.removeLast(logs.count - 30)
        }
    }

    // MARK: - Servidor

    func start() {
        if server != nil {
            return
        }
        addresses = NetworkInfo.localIPv4Addresses()
        attempt = 0
        state = .starting
        startAttempt(port: basePort)
    }

    private func startAttempt(port: UInt16) {
        let sharedInfo = self.sharedInfo
        let router = AppRouter(library: .shared, infoProvider: { sharedInfo.response() })
        let newServer = HTTPServer(port: port, handler: { request in
            await router.handle(request)
        })
        newServer.onStateChange = { [weak self] listenerState in
            Task { @MainActor in
                self?.handleListenerState(listenerState, port: port)
            }
        }
        do {
            try newServer.start(serviceName: serviceName)
            server = newServer
            appendLog("Iniciando servidor en el puerto \(port)…")
        } catch {
            state = .failed(error.localizedDescription)
            appendLog("No se pudo iniciar: \(error.localizedDescription)")
        }
    }

    private func handleListenerState(_ listenerState: NWListener.State, port: UInt16) {
        switch listenerState {
        case .ready:
            sharedInfo.setPort(Int(port))
            currentPort = Int(port)
            state = .running(port: Int(port))
            UIApplication.shared.isIdleTimerDisabled = true
            addresses = NetworkInfo.localIPv4Addresses()
            appendLog("Servidor activo en el puerto \(port).")
        case .failed(let error):
            server?.stop()
            server = nil
            if attempt < maxPortAttempts {
                attempt += 1
                let nextPort = basePort + attempt
                appendLog("Puerto \(port) no disponible; probando \(nextPort)…")
                startAttempt(port: nextPort)
            } else {
                state = .failed(error.localizedDescription)
                appendLog("No se pudo abrir ningún puerto: \(error.localizedDescription)")
            }
        case .waiting(let error):
            appendLog("Esperando red (\(error.localizedDescription))…")
        default:
            break
        }
    }

    func stop() {
        server?.stop()
        server = nil
        UIApplication.shared.isIdleTimerDisabled = false
        currentPort = 0
        state = .stopped
        appendLog("Servidor detenido.")
    }

    func toggleServer() {
        switch state {
        case .running, .starting:
            stop()
        case .stopped, .failed:
            start()
        }
    }

    // MARK: - Permisos

    func refreshPhotoStatus() {
        photoStatus = PHPhotoLibrary.authorizationStatus(for: .readWrite)
    }

    func requestPhotoAccess() async {
        let status = await PhotoLibrary.shared.requestAuthorization()
        photoStatus = status
    }

    func openSettings() {
        if let url = URL(string: UIApplication.openSettingsURLString) {
            UIApplication.shared.open(url)
        }
    }

    // MARK: - Ciclo de vida / segundo plano

    func scenePhaseChanged(_ phase: ScenePhase) {
        switch phase {
        case .background:
            backgroundNote = "En segundo plano iOS solo deja terminar la descarga en curso (unos 30 s). Vuelve a PasaFotos para seguir transfiriendo."
            beginShortBackgroundTask()
        case .active:
            endBackgroundTask()
            backgroundNote = ""
            refreshPhotoStatus()
            addresses = NetworkInfo.localIPv4Addresses()
        default:
            break
        }
    }

    private func beginShortBackgroundTask() {
        guard backgroundTask == .invalid else { return }
        backgroundTask = UIApplication.shared.beginBackgroundTask(withName: "PasaFotos-transferencia") { [weak self] in
            Task { @MainActor in
                self?.endBackgroundTask()
            }
        }
    }

    private func endBackgroundTask() {
        guard backgroundTask != .invalid else { return }
        UIApplication.shared.endBackgroundTask(backgroundTask)
        backgroundTask = .invalid
    }
}

/// Almacenamiento mínimo en UserDefaults.
enum KeyValueStore {
    private static let suffixKey = "pasafotos.service.suffix"

    static var serviceSuffix: String {
        get { UserDefaults.standard.string(forKey: suffixKey) ?? "" }
        set { UserDefaults.standard.set(newValue, forKey: suffixKey) }
    }
}
