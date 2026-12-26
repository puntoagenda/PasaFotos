import Foundation

/// Punto de entrada del análisis: elige el analizador según el tipo de archivo
/// y calcula la puntuación de salud a partir de los problemas encontrados.
enum Analyzer {
    static func analyze(info: ExportInfo, level: AnalysisLevel) async -> AnalysisReport {
        let issues: [AnalysisIssue]
        let metrics: [String: Double]

        switch info.kind {
        case .photo:
            let result = ImageAnalyzer.analyze(url: info.url, fileSize: info.size, level: level)
            issues = result.issues
            metrics = result.metrics
        case .video:
            let result = await VideoAnalyzer.analyze(url: info.url, fileSize: info.size, level: level)
            issues = result.issues
            metrics = result.metrics
        }

        let errors = issues.filter { $0.severity == .error }.count
        let warnings = issues.filter { $0.severity == .warning }.count
        let infos = issues.filter { $0.severity == .info }.count
        let health = max(0, 100 - errors * 35 - warnings * 8 - infos * 1)

        return AnalysisReport(
            id: info.id,
            level: level,
            kind: info.kind,
            sha256: info.sha256,
            size: info.size,
            passed: errors == 0,
            health: health,
            issues: issues,
            metrics: metrics
        )
    }
}
