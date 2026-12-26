import Foundation

// MARK: - Protocolo HTTP (JSON)

enum AssetKind: String, Codable, Sendable {
    case photo
    case video
}

struct AssetSummary: Codable, Sendable, Identifiable {
    var id: String
    var name: String
    var kind: AssetKind
    var createdAt: String?
    var width: Int
    var height: Int
    var duration: Double?
    var edited: Bool
    var favorite: Bool
    /// Tamaño en bytes. Es nil hasta que el archivo se ha exportado a la caché.
    var size: Int64?
}

struct AssetListResponse: Codable, Sendable {
    var total: Int
    var offset: Int
    var count: Int
    var items: [AssetSummary]
}

struct InfoResponse: Codable, Sendable {
    var app: String
    var version: String
    var proto: Int
    var device: String
    var name: String
    var port: Int
    var background: String
}

struct PrepareResponse: Codable, Sendable {
    var id: String
    var name: String
    var kind: AssetKind
    var size: Int64
    var sha256: String
    var edited: Bool
}

struct ErrorResponse: Codable, Sendable {
    var error: String
}

// MARK: - Análisis

enum AnalysisLevel: String, Codable, Sendable, CaseIterable {
    /// Ligero: contenedor, cabeceras y muestra inicial.
    case light
    /// Normal: además decodifica todo el video y todo el audio.
    case normal
    /// Estricto: además analiza el audio muestra a muestra (clics, saturación,
    /// silencios, desfase A/V, huecos de frames) y todas las imágenes del contenedor.
    case strict

    var displayName: String {
        switch self {
        case .light: return "Ligero"
        case .normal: return "Normal"
        case .strict: return "Estricto"
        }
    }
}

enum IssueSeverity: String, Codable, Sendable {
    case info
    case warning
    case error
}

struct AnalysisIssue: Codable, Sendable {
    var severity: IssueSeverity
    var code: String
    var message: String
}

struct AnalysisReport: Codable, Sendable {
    var id: String
    var level: AnalysisLevel
    var kind: AssetKind
    var sha256: String
    var size: Int64
    /// true si no hay ningún problema de severidad `error`.
    var passed: Bool
    /// Salud estimada 0...100.
    var health: Int
    var issues: [AnalysisIssue]
    var metrics: [String: Double]
}
