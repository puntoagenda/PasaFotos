import Foundation
import Photos
import CryptoKit

struct ExportInfo: Sendable {
    let id: String
    let name: String
    let kind: AssetKind
    let url: URL
    let size: Int64
    let sha256: String
    let edited: Bool

    func prepareResponse() -> PrepareResponse {
        PrepareResponse(id: id, name: name, kind: kind, size: size, sha256: sha256, edited: edited)
    }
}

enum LibraryError: LocalizedError {
    case notAuthorized
    case notFound
    case noResource
    case exportFailed(String)
    case emptyFile

    var errorDescription: String? {
        switch self {
        case .notAuthorized:
            return "Sin permiso para acceder a la fototeca. Activa el acceso en Ajustes > PasaFotos > Fotos."
        case .notFound:
            return "El elemento ya no existe en la fototeca."
        case .noResource:
            return "No se encontró un archivo original para este elemento."
        case .exportFailed(let reason):
            return "No se pudo exportar el archivo: \(reason)"
        case .emptyFile:
            return "El archivo exportado está vacío (0 bytes)."
        }
    }
}

/// Caja segura para el estado compartido entre los callbacks de
/// PHAssetResourceManager (que se invocan de forma serializada).
private final class ExportBox: @unchecked Sendable {
    private let lock = NSLock()
    private let handle: FileHandle
    private var hasher = SHA256()
    private var bytes: Int64 = 0
    private var failure: Error?

    init(handle: FileHandle) {
        self.handle = handle
    }

    func append(_ data: Data) {
        lock.lock()
        defer { lock.unlock() }
        guard failure == nil else { return }
        do {
            try handle.write(contentsOf: data)
            hasher.update(data: data)
            bytes += Int64(data.count)
        } catch {
            failure = error
        }
    }

    func finish() throws -> (size: Int64, sha256: String) {
        lock.lock()
        defer { lock.unlock() }
        if let failure { throw failure }
        try handle.close()
        let digest = hasher.finalize().map { String(format: "%02x", $0) }.joined()
        return (bytes, digest)
    }

    func abort() {
        lock.lock()
        defer { lock.unlock() }
        try? handle.close()
    }
}

actor PhotoLibrary {
    static let shared = PhotoLibrary()

    private let cacheDir: URL
    private var exports: [String: ExportInfo] = [:]
    private var inFlight: [String: Task<ExportInfo, Error>] = [:]
    private let isoFormatter: ISO8601DateFormatter

    init() {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("PasaFotos", isDirectory: true)
        cacheDir = base
        try? FileManager.default.createDirectory(at: base, withIntermediateDirectories: true)
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime]
        isoFormatter = formatter
    }

    // MARK: - Permisos

    func requestAuthorization() async -> PHAuthorizationStatus {
        let current = PHPhotoLibrary.authorizationStatus(for: .readWrite)
        if current != .notDetermined { return current }
        return await withCheckedContinuation { (continuation: CheckedContinuation<PHAuthorizationStatus, Never>) in
            PHPhotoLibrary.requestAuthorization(for: .readWrite) { status in
                continuation.resume(returning: status)
            }
        }
    }

    func currentAuthorization() -> PHAuthorizationStatus {
        PHPhotoLibrary.authorizationStatus(for: .readWrite)
    }

    // MARK: - Listado

    private func fetchAssets(kind: AssetKind?) -> PHFetchResult<PHAsset> {
        let options = PHFetchOptions()
        options.sortDescriptors = [NSSortDescriptor(key: "creationDate", ascending: false)]
        options.includeHiddenAssets = false
        if let kind {
            let mediaType: PHAssetMediaType = (kind == .video) ? .video : .image
            options.predicate = NSPredicate(format: "mediaType == %d", mediaType.rawValue)
        }
        return PHAsset.fetchAssets(with: options)
    }

    private func fetchAsset(id: String) -> PHAsset? {
        PHAsset.fetchAssets(withLocalIdentifiers: [id], options: nil).firstObject
    }

    private func summary(for asset: PHAsset) -> AssetSummary {
        let isVideo = asset.mediaType == .video
        let resourceType: PHAssetResourceType = isVideo ? .video : .photo
        let resources = PHAssetResource.assetResources(for: asset)
        let resource = resources.first(where: { $0.type == resourceType })
            ?? resources.first(where: { $0.type == .fullSizeVideo || $0.type == .fullSizePhoto })
            ?? resources.first
        let name = resource?.originalFilename ?? "\(isVideo ? "video" : "foto")-\(asset.localIdentifier.replacingOccurrences(of: "/", with: "_"))"
        let cachedSize = exports[asset.localIdentifier]?.size
        return AssetSummary(
            id: asset.localIdentifier,
            name: name,
            kind: isVideo ? .video : .photo,
            createdAt: asset.creationDate.map { isoFormatter.string(from: $0) },
            width: asset.pixelWidth,
            height: asset.pixelHeight,
            duration: isVideo ? asset.duration : nil,
            edited: asset.hasAdjustments,
            favorite: asset.isFavorite,
            size: cachedSize
        )
    }

    func fetchSummaries(offset: Int, limit: Int, kind: AssetKind?) -> AssetListResponse {
        let assets = fetchAssets(kind: kind)
        let total = assets.count
        let start = max(0, min(offset, total))
        let count = max(0, min(limit, total - start))
        var items: [AssetSummary] = []
        items.reserveCapacity(count)
        for index in start..<(start + count) {
            items.append(summary(for: assets.object(at: index)))
        }
        return AssetListResponse(total: total, offset: start, count: items.count, items: items)
    }

    // MARK: - Exportación a caché

    private func chooseResource(for asset: PHAsset) -> PHAssetResource? {
        let resources = PHAssetResource.assetResources(for: asset)
        let isVideo = asset.mediaType == .video
        let preferred: [PHAssetResourceType]
        if isVideo {
            // Si hay ediciones, la versión "fullSize" contiene el resultado editado.
            preferred = asset.hasAdjustments ? [.fullSizeVideo, .video] : [.video, .fullSizeVideo]
        } else {
            preferred = asset.hasAdjustments ? [.fullSizePhoto, .photo] : [.photo, .fullSizePhoto]
        }
        for type in preferred {
            if let match = resources.first(where: { $0.type == type }) {
                return match
            }
        }
        return nil
    }

    private func safeComponent(_ id: String) -> String {
        let allowed = CharacterSet.alphanumerics
        let scalars = id.unicodeScalars.map { allowed.contains($0) ? String($0) : "_" }
        let value = scalars.joined()
        return value.isEmpty ? "asset" : value
    }

    private func sanitizeFilename(_ name: String) -> String {
        let cleaned = name
            .replacingOccurrences(of: "/", with: "_")
            .replacingOccurrences(of: "\\", with: "_")
            .replacingOccurrences(of: ":", with: "_")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        if cleaned.isEmpty || cleaned == "." || cleaned == ".." {
            return "archivo.bin"
        }
        return cleaned
    }

    /// Exporta el archivo original (o su versión editada) a la caché temporal y
    /// devuelve su tamaño y SHA-256. Si ya estaba exportado, reutiliza la caché.
    func export(id: String, progress: (@Sendable (Double) -> Void)? = nil) async throws -> ExportInfo {
        if let existing = exports[id], FileManager.default.fileExists(atPath: existing.url.path) {
            return existing
        }
        if let running = inFlight[id] {
            return try await running.value
        }
        let task = Task<ExportInfo, Error> {
            try await self.performExport(id: id, progress: progress)
        }
        inFlight[id] = task
        defer { inFlight[id] = nil }
        return try await task.value
    }

    private func performExport(id: String, progress: (@Sendable (Double) -> Void)?) async throws -> ExportInfo {
        guard let asset = fetchAsset(id: id) else {
            throw LibraryError.notFound
        }
        guard let resource = chooseResource(for: asset) else {
            throw LibraryError.noResource
        }
        let isVideo = asset.mediaType == .video
        let kind: AssetKind = isVideo ? .video : .photo
        let originalName = resource.originalFilename.isEmpty
            ? (isVideo ? "video.mov" : "foto.heic")
            : resource.originalFilename
        let directory = cacheDir.appendingPathComponent(safeComponent(id), isDirectory: true)
        try? FileManager.default.removeItem(at: directory)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        let destination = directory.appendingPathComponent(sanitizeFilename(originalName))

        let written = try await writeResource(resource, to: destination, progress: progress)
        if written.size <= 0 {
            try? FileManager.default.removeItem(at: destination)
            throw LibraryError.emptyFile
        }
        let info = ExportInfo(
            id: id,
            name: originalName,
            kind: kind,
            url: destination,
            size: written.size,
            sha256: written.sha256,
            edited: asset.hasAdjustments
        )
        exports[id] = info
        return info
    }

    private func writeResource(
        _ resource: PHAssetResource,
        to url: URL,
        progress: (@Sendable (Double) -> Void)?
    ) async throws -> (size: Int64, sha256: String) {
        try? FileManager.default.removeItem(at: url)
        guard FileManager.default.createFile(atPath: url.path, contents: nil) else {
            throw LibraryError.exportFailed("No se pudo crear el archivo temporal")
        }
        let handle = try FileHandle(forWritingTo: url)
        let box = ExportBox(handle: handle)

        let options = PHAssetResourceRequestOptions()
        options.isNetworkAccessAllowed = true
        if let progress {
            options.progressHandler = { value in
                progress(value)
            }
        }

        do {
            try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
                PHAssetResourceManager.default().requestData(
                    for: resource,
                    options: options,
                    dataReceivedHandler: { data in
                        box.append(data)
                    },
                    completionHandler: { error in
                        if let error {
                            continuation.resume(throwing: LibraryError.exportFailed(error.localizedDescription))
                        } else {
                            continuation.resume(returning: ())
                        }
                    }
                )
            }
        } catch {
            box.abort()
            try? FileManager.default.removeItem(at: url)
            throw error
        }

        do {
            let result = try box.finish()
            if result.size <= 0 {
                try? FileManager.default.removeItem(at: url)
                throw LibraryError.emptyFile
            }
            return result
        } catch {
            try? FileManager.default.removeItem(at: url)
            throw LibraryError.exportFailed(error.localizedDescription)
        }
    }

    /// Devuelve la copia en caché del elemento, exportándolo si hace falta.
    func cachedExport(id: String) async throws -> ExportInfo {
        try await export(id: id)
    }

    func existingExport(id: String) -> ExportInfo? {
        if let info = exports[id], FileManager.default.fileExists(atPath: info.url.path) {
            return info
        }
        return nil
    }

    func removeExport(id: String) {
        exports[id] = nil
        let directory = cacheDir.appendingPathComponent(safeComponent(id), isDirectory: true)
        try? FileManager.default.removeItem(at: directory)
    }

    func clearCache() {
        exports.removeAll()
        try? FileManager.default.removeItem(at: cacheDir)
        try? FileManager.default.createDirectory(at: cacheDir, withIntermediateDirectories: true)
    }
}
