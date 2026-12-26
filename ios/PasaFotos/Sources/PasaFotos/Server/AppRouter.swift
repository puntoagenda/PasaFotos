import Foundation

/// Enrutador de la API HTTP de PasaFotos.
///
///   GET    /api/info
///   GET    /api/assets?offset=0&limit=200&kind=photo|video
///   GET    /api/assets/{id}/meta
///   POST   /api/assets/{id}/prepare
///   POST   /api/assets/{id}/analyze      body: {"level":"light|normal|strict"}
///   GET    /api/assets/{id}/download     (soporta Range)
///   DELETE /api/assets/{id}/cache
final class AppRouter: @unchecked Sendable {
    private let library: PhotoLibrary
    private let infoProvider: @Sendable () -> InfoResponse

    init(library: PhotoLibrary = .shared, infoProvider: @escaping @Sendable () -> InfoResponse) {
        self.library = library
        self.infoProvider = infoProvider
    }

    private struct AnalyzeRequest: Decodable {
        var level: String
    }

    func handle(_ request: HTTPRequest) async -> HTTPResponse {
        let rawParts = request.path.split(separator: "/", omittingEmptySubsequences: true).map(String.init)
        let parts = rawParts.map { $0.removingPercentEncoding ?? $0 }

        if parts == ["api", "info"] {
            guard request.method == "GET" else { return .error(405, "Método no permitido.") }
            return .json(infoProvider())
        }

        if parts == ["api", "assets"] {
            guard request.method == "GET" else { return .error(405, "Método no permitido.") }
            let offset = max(0, Int(request.query["offset"] ?? "0") ?? 0)
            let limit = min(5000, max(1, Int(request.query["limit"] ?? "200") ?? 200))
            let kind = request.query["kind"].flatMap { AssetKind(rawValue: $0) }
            let result = await library.fetchSummaries(offset: offset, limit: limit, kind: kind)
            return .json(result)
        }

        if parts.count == 4, parts[0] == "api", parts[1] == "assets" {
            let id = parts[2]
            let action = parts[3]
            switch action {
            case "meta":
                guard request.method == "GET" else { return .error(405, "Método no permitido.") }
                if let info = await library.existingExport(id: id) {
                    return .json(info.prepareResponse())
                }
                return .error(409, "El archivo todavía no está preparado en la caché del iPhone.")
            case "prepare":
                guard request.method == "POST" else { return .error(405, "Método no permitido.") }
                do {
                    let info = try await library.export(id: id)
                    return .json(info.prepareResponse())
                } catch {
                    return Self.map(error)
                }
            case "analyze":
                guard request.method == "POST" else { return .error(405, "Método no permitido.") }
                guard let payload = try? JSONDecoder().decode(AnalyzeRequest.self, from: request.body),
                      let level = AnalysisLevel(rawValue: payload.level.lowercased()) else {
                    return .error(400, "Nivel de análisis inválido. Valores: light, normal, strict.")
                }
                do {
                    let info = try await library.export(id: id)
                    let report = await Analyzer.analyze(info: info, level: level)
                    return .json(report)
                } catch {
                    return Self.map(error)
                }
            case "download":
                guard request.method == "GET" else { return .error(405, "Método no permitido.") }
                guard let info = await library.existingExport(id: id) else {
                    return .error(409, "El archivo todavía no está preparado. Llama primero a /prepare.")
                }
                return downloadResponse(info: info, request: request)
            case "cache":
                guard request.method == "DELETE" else { return .error(405, "Método no permitido.") }
                await library.removeExport(id: id)
                return HTTPResponse(status: 204, headers: [:], body: .data(Data()))
            default:
                return .error(404, "Acción desconocida: \(action)")
            }
        }

        return .error(404, "Ruta no encontrada.")
    }

    // MARK: - Descarga

    private func downloadResponse(info: ExportInfo, request: HTTPRequest) -> HTTPResponse {
        let total = info.size
        var headers: [String: String] = [
            "Content-Type": "application/octet-stream",
            "Accept-Ranges": "bytes",
            "ETag": "\"\(info.sha256)\"",
            "X-Content-SHA256": info.sha256,
            "Content-Disposition": "attachment; filename=\"\(Self.asciiFilename(info.name))\"",
        ]

        if let rangeHeader = request.header("range") {
            guard let range = Self.parseRange(rangeHeader, total: total) else {
                headers["Content-Range"] = "bytes */\(total)"
                return HTTPResponse(status: 416, headers: headers, body: .data(Data()))
            }
            headers["Content-Range"] = "bytes \(range.start)-\(range.start + range.length - 1)/\(total)"
            return HTTPResponse(
                status: 206,
                headers: headers,
                body: .file(url: info.url, offset: range.start, length: range.length)
            )
        }

        return HTTPResponse(
            status: 200,
            headers: headers,
            body: .file(url: info.url, offset: 0, length: total)
        )
    }

    /// Soporta `bytes=a-b`, `bytes=a-` y `bytes=-n`.
    static func parseRange(_ header: String, total: Int64) -> (start: Int64, length: Int64)? {
        let trimmed = header.trimmingCharacters(in: .whitespaces)
        guard trimmed.lowercased().hasPrefix("bytes="), total > 0 else { return nil }
        let spec = String(trimmed.dropFirst("bytes=".count)).trimmingCharacters(in: .whitespaces)
        // Solo un rango (no multipart).
        guard !spec.contains(",") else { return nil }
        let pieces = spec.split(separator: "-", maxSplits: 1, omittingEmptySubsequences: false)
        guard pieces.count == 2 else { return nil }
        let startText = String(pieces[0])
        let endText = String(pieces[1])

        if startText.isEmpty {
            guard let suffix = Int64(endText), suffix > 0 else { return nil }
            let length = min(suffix, total)
            return (total - length, length)
        }
        guard let start = Int64(startText), start >= 0, start < total else { return nil }
        if endText.isEmpty {
            return (start, total - start)
        }
        guard let end = Int64(endText), end >= start else { return nil }
        let clampedEnd = min(end, total - 1)
        return (start, clampedEnd - start + 1)
    }

    static func asciiFilename(_ name: String) -> String {
        let allowed = CharacterSet(charactersIn: "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-")
        let scalars = name.unicodeScalars.map { allowed.contains($0) ? String($0) : "_" }
        let value = scalars.joined()
        return value.isEmpty ? "archivo.bin" : value
    }

    private static func map(_ error: Error) -> HTTPResponse {
        if let libraryError = error as? LibraryError {
            switch libraryError {
            case .notAuthorized:
                return .error(403, libraryError.localizedDescription)
            case .notFound:
                return .error(404, libraryError.localizedDescription)
            case .noResource, .exportFailed, .emptyFile:
                return .error(500, libraryError.localizedDescription)
            }
        }
        return .error(500, error.localizedDescription)
    }
}
