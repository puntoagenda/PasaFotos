import Foundation
import ImageIO
import CoreGraphics

/// Análisis de fotos y de imágenes dentro de contenedores (HEIC, JPEG, PNG, ...).
///
/// - Ligero: abre el contenedor, lee dimensiones/tipo y decodifica una miniatura.
/// - Normal: además decodifica la imagen completa a resolución real y comprueba
///   que el flujo de datos termina correctamente (detecta truncados).
/// - Estricto: además decodifica todas las imágenes del contenedor, comprueba el
///   estado de cada una y analiza estadísticas de píxeles (negras/blancas).
enum ImageAnalyzer {
    static func analyze(url: URL, fileSize: Int64, level: AnalysisLevel) -> (issues: [AnalysisIssue], metrics: [String: Double]) {
        var issues: [AnalysisIssue] = []
        var metrics: [String: Double] = [:]

        let sourceOptions: [CFString: Any] = [kCGImageSourceShouldCache: false]
        guard let source = CGImageSourceCreateWithURL(url as CFURL, sourceOptions as CFDictionary) else {
            issues.append(AnalysisIssue(
                severity: .error,
                code: "image_unreadable",
                message: "No se pudo abrir la imagen: el contenedor es ilegible o está dañado."
            ))
            return (issues, metrics)
        }

        let count = CGImageSourceGetCount(source)
        metrics["imageCount"] = Double(count)
        if count == 0 {
            issues.append(AnalysisIssue(
                severity: .error,
                code: "image_empty",
                message: "El archivo no contiene ninguna imagen."
            ))
            return (issues, metrics)
        }

        let properties = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any]
        let width = (properties?[kCGImagePropertyPixelWidth] as? NSNumber)?.intValue ?? 0
        let height = (properties?[kCGImagePropertyPixelHeight] as? NSNumber)?.intValue ?? 0
        let orientation = (properties?[kCGImagePropertyOrientation] as? NSNumber)?.intValue ?? 1
        metrics["width"] = Double(width)
        metrics["height"] = Double(height)
        metrics["orientation"] = Double(orientation)

        if width <= 0 || height <= 0 {
            issues.append(AnalysisIssue(
                severity: .error,
                code: "image_invalid_dimensions",
                message: "La imagen declara dimensiones inválidas (\(width)×\(height))."
            ))
        }
        if properties == nil {
            issues.append(AnalysisIssue(
                severity: .error,
                code: "image_missing_properties",
                message: "No se pudieron leer las propiedades de la imagen (cabecera dañada)."
            ))
        }

        // --- Ligero: miniatura ---
        let thumbOptions: [CFString: Any] = [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceThumbnailMaxPixelSize: 512,
            kCGImageSourceCreateThumbnailWithTransform: true,
            kCGImageSourceShouldCacheImmediately: true,
        ]
        if CGImageSourceCreateThumbnailAtIndex(source, 0, thumbOptions as CFDictionary) == nil {
            issues.append(AnalysisIssue(
                severity: .error,
                code: "image_thumbnail_failed",
                message: "No se pudo decodificar ni siquiera una miniatura: los datos de la imagen están dañados."
            ))
        }
        if level == .light {
            return (issues, metrics)
        }

        // --- Normal: decodificación completa ---
        let maxPixel = max(max(width, height), 1)
        let fullOptions: [CFString: Any] = [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceThumbnailMaxPixelSize: maxPixel,
            kCGImageSourceCreateThumbnailWithTransform: false,
            kCGImageSourceShouldCacheImmediately: true,
        ]
        let fullImage = CGImageSourceCreateThumbnailAtIndex(source, 0, fullOptions as CFDictionary)
        if let fullImage {
            metrics["decodedWidth"] = Double(fullImage.width)
            metrics["decodedHeight"] = Double(fullImage.height)
            if fullImage.width <= 0 || fullImage.height <= 0 {
                issues.append(AnalysisIssue(
                    severity: .error,
                    code: "image_decode_invalid",
                    message: "La imagen decodificada no tiene píxeles válidos."
                ))
            }
            if let stats = pixelStats(of: fullImage) {
                metrics["meanLuma"] = stats.mean
                metrics["lumaStdDev"] = stats.stdev
                if stats.stdev < 0.015 && (stats.mean < 0.02 || stats.mean > 0.98) {
                    issues.append(AnalysisIssue(
                        severity: .warning,
                        code: "image_blank",
                        message: stats.mean < 0.02
                            ? "La imagen es casi completamente negra (posible foto dañada o tomada con el sensor tapado)."
                            : "La imagen es casi completamente blanca (posible foto sobreexpuesta o dañada)."
                    ))
                }
            }
        } else {
            issues.append(AnalysisIssue(
                severity: .error,
                code: "image_decode_failed",
                message: "No se pudo decodificar la imagen completa: los datos están dañados o el archivo está truncado."
            ))
        }

        let status = CGImageSourceGetStatusAtIndex(source, 0)
        if status != .statusComplete {
            issues.append(AnalysisIssue(
                severity: status == .statusInvalidData ? .error : .warning,
                code: "image_incomplete",
                message: status == .statusInvalidData
                    ? "ImageIO marca la imagen como inválida."
                    : "La imagen no está completa (posible archivo truncado o descarga inacabada)."
            ))
        }

        if level == .normal {
            return (issues, metrics)
        }

        // --- Estricto: todas las imágenes del contenedor ---
        if count > 1 {
            var failed = 0
            for index in 1..<count {
                let decodeOptions: [CFString: Any] = [kCGImageSourceShouldCacheImmediately: true]
                if CGImageSourceCreateImageAtIndex(source, index, decodeOptions as CFDictionary) == nil {
                    failed += 1
                }
            }
            metrics["imageDecodeFailures"] = Double(failed)
            if failed > 0 {
                issues.append(AnalysisIssue(
                    severity: .warning,
                    code: "image_aux_decode_failed",
                    message: "\(failed) de \(count - 1) imágenes auxiliares del contenedor no se pudieron decodificar."
                ))
            }
            for index in 0..<count {
                let indexStatus = CGImageSourceGetStatusAtIndex(source, index)
                if indexStatus == .statusInvalidData || indexStatus == .statusUnexpectedEOF {
                    issues.append(AnalysisIssue(
                        severity: .warning,
                        code: "image_frame_incomplete",
                        message: "La imagen nº \(index + 1) de \(count) está incompleta o dañada."
                    ))
                }
            }
        }

        if CGImageSourceGetStatus(source) != .statusComplete {
            issues.append(AnalysisIssue(
                severity: .warning,
                code: "image_container_incomplete",
                message: "El contenedor de la imagen no se leyó por completo (posible truncado)."
            ))
        }

        return (issues, metrics)
    }

    /// Reduce la imagen a 32×32 y devuelve la luminancia media y su desviación.
    private static func pixelStats(of image: CGImage) -> (mean: Double, stdev: Double)? {
        let side = 32
        var pixels = [UInt8](repeating: 0, count: side * side * 4)
        let colorSpace = CGColorSpaceCreateDeviceRGB()
        let bitmapInfo = CGImageAlphaInfo.premultipliedLast.rawValue

        let drawn: Bool = pixels.withUnsafeMutableBytes { buffer -> Bool in
            guard let base = buffer.baseAddress,
                  let context = CGContext(
                      data: base,
                      width: side,
                      height: side,
                      bitsPerComponent: 8,
                      bytesPerRow: side * 4,
                      space: colorSpace,
                      bitmapInfo: bitmapInfo
                  ) else {
                return false
            }
            context.interpolationQuality = .low
            context.draw(image, in: CGRect(x: 0, y: 0, width: side, height: side))
            return true
        }
        guard drawn else { return nil }

        var sum = 0.0
        var sumSquares = 0.0
        var index = 0
        while index + 3 < pixels.count {
            let r = Double(pixels[index])
            let g = Double(pixels[index + 1])
            let b = Double(pixels[index + 2])
            let luma = (0.299 * r + 0.587 * g + 0.114 * b) / 255.0
            sum += luma
            sumSquares += luma * luma
            index += 4
        }
        let n = Double(side * side)
        let mean = sum / n
        let variance = max(0, sumSquares / n - mean * mean)
        return (mean, variance.squareRoot())
    }
}
