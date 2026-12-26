import Foundation
import AVFoundation
import CoreMedia
import CoreVideo
import AudioToolbox

/// Análisis de videos (contenedor, pista de video y pista de audio).
///
/// - Ligero: abre el contenedor, comprueba que es reproducible, que existen
///   pistas válidas, y lee el primer bloque de video y de audio.
/// - Normal: además decodifica el video completo (todos los frames) y el audio
///   completo, calculando pico, RMS, saturación (clipping) y silencios.
/// - Estricto: además detecta clics y offset DC en el audio, silencios internos
///   largos, desfase audio/video, huecos o saltos en los timestamps del video.
enum VideoAnalyzer {

    private static let blockSamples = 4410 // 0,1 s a 44,1 kHz
    private static let silenceThreshold = 0.001 // ~ -60 dBFS

    static func analyze(url: URL, fileSize: Int64, level: AnalysisLevel) async -> (issues: [AnalysisIssue], metrics: [String: Double]) {
        var issues: [AnalysisIssue] = []
        var metrics: [String: Double] = [:]

        let asset = AVURLAsset(url: url, options: [AVURLAssetPreferPreciseDurationAndTimingKey: true])

        do {
            let isPlayable = try await asset.load(.isPlayable)
            let duration = try await asset.load(.duration)
            let videoTracks = try await asset.loadTracks(withMediaType: .video)
            let audioTracks = try await asset.loadTracks(withMediaType: .audio)

            let seconds = duration.seconds
            let safeDuration = (seconds.isFinite && seconds > 0) ? seconds : 0
            metrics["duration"] = safeDuration
            metrics["videoTracks"] = Double(videoTracks.count)
            metrics["audioTracks"] = Double(audioTracks.count)

            if !isPlayable {
                issues.append(AnalysisIssue(
                    severity: .error,
                    code: "video_not_playable",
                    message: "El video no es reproducible: el contenedor o los códecs están dañados."
                ))
            }
            if safeDuration <= 0 {
                issues.append(AnalysisIssue(
                    severity: .error,
                    code: "video_invalid_duration",
                    message: "El video tiene una duración inválida (0 s)."
                ))
            }
            guard let videoTrack = videoTracks.first else {
                issues.append(AnalysisIssue(
                    severity: .error,
                    code: "video_no_video_track",
                    message: "El archivo no contiene ninguna pista de video."
                ))
                return (issues, metrics)
            }

            let naturalSize: CGSize = (try? await videoTrack.load(.naturalSize)) ?? .zero
            let videoRange: CMTimeRange? = try? await videoTrack.load(.timeRange)
            let fps: Float = (try? await videoTrack.load(.nominalFrameRate)) ?? 0
            let formatDescriptions: [CMFormatDescription] = (try? await videoTrack.load(.formatDescriptions)) ?? []

            metrics["videoWidth"] = Double(naturalSize.width)
            metrics["videoHeight"] = Double(naturalSize.height)
            metrics["fps"] = Double(fps)
            metrics["videoFormats"] = Double(formatDescriptions.count)

            if naturalSize.width <= 0 || naturalSize.height <= 0 {
                issues.append(AnalysisIssue(
                    severity: .error,
                    code: "video_invalid_dimensions",
                    message: "La pista de video declara dimensiones inválidas (\(Int(naturalSize.width))×\(Int(naturalSize.height)))."
                ))
            }
            if formatDescriptions.isEmpty {
                issues.append(AnalysisIssue(
                    severity: .error,
                    code: "video_no_format",
                    message: "No se pudo leer la descripción del formato de video (cabecera dañada)."
                ))
            }

            // MARK: Pista de video
            let light = level == .light
            let videoPass = readVideoTrack(asset: asset, track: videoTrack, full: !light)
            metrics["videoSamples"] = Double(videoPass.samples)
            if !light {
                metrics["videoFrames"] = Double(videoPass.frames)
                metrics["videoDecodedBytes"] = Double(videoPass.bytes)
                metrics["videoInvalidBuffers"] = Double(videoPass.invalidBuffers)
            }

            if videoPass.failed {
                issues.append(AnalysisIssue(
                    severity: .error,
                    code: light ? "video_start_failed" : "video_decode_failed",
                    message: light
                        ? "No se pudo leer el primer bloque de video: \(videoPass.failureMessage ?? "error desconocido")."
                        : "Error al decodificar el video: \(videoPass.failureMessage ?? "error desconocido")."
                ))
            } else if videoPass.samples == 0 {
                issues.append(AnalysisIssue(
                    severity: .error,
                    code: "video_empty",
                    message: "La pista de video no contiene ningún frame legible."
                ))
            }

            if !light && !videoPass.failed {
                if videoPass.invalidBuffers > 0 {
                    issues.append(AnalysisIssue(
                        severity: .error,
                        code: "video_invalid_frames",
                        message: "\(videoPass.invalidBuffers) frame(s) no se pudieron decodificar a píxeles."
                    ))
                }
                if !videoPass.completed {
                    issues.append(AnalysisIssue(
                        severity: .error,
                        code: "video_decode_incomplete",
                        message: "La decodificación del video se detuvo antes de llegar al final del archivo (datos dañados o truncados)."
                    ))
                }
                if fps > 0 && safeDuration > 0 {
                    let expected = Double(fps) * safeDuration
                    metrics["videoExpectedFrames"] = expected
                    if expected >= 5 && Double(videoPass.frames) < expected * 0.85 {
                        issues.append(AnalysisIssue(
                            severity: .warning,
                            code: "video_missing_frames",
                            message: "Se decodificaron \(videoPass.frames) frames de unos \(Int(expected.rounded())) esperados: podrían faltar frames."
                        ))
                    }
                }
            }

            if level == .strict && !videoPass.failed && videoPass.samples > 0 {
                if videoPass.nonMonotonic > 0 {
                    issues.append(AnalysisIssue(
                        severity: .warning,
                        code: "video_timestamp_error",
                        message: "Se detectaron \(videoPass.nonMonotonic) saltos atrás en los timestamps del video."
                    ))
                }
                if fps > 0 && videoPass.samples > 10 {
                    let expectedInterval = 1.0 / Double(fps)
                    let threshold = max(0.5, expectedInterval * 4)
                    if videoPass.maxGap > threshold {
                        issues.append(AnalysisIssue(
                            severity: .warning,
                            code: "video_frame_gap",
                            message: "Hueco de \(String(format: "%.2f", videoPass.maxGap)) s entre frames consecutivos (posible tramo perdido)."
                        ))
                    }
                }
            }

            // MARK: Pista de audio
            if let audioTrack = audioTracks.first {
                let audioRange: CMTimeRange? = try? await audioTrack.load(.timeRange)
                let audioPass = readAudioTrack(asset: asset, track: audioTrack, full: !light)

                metrics["audioSamples"] = Double(audioPass.samples)
                metrics["audioDuration"] = Double(audioPass.samples) / 44100.0
                metrics["audioPeakDb"] = audioPass.peak > 0 ? 20 * log10(audioPass.peak) : -120
                metrics["audioRmsDb"] = audioPass.rms > 0 ? 20 * log10(audioPass.rms) : -120
                metrics["audioClippedSamples"] = Double(audioPass.clipped)
                metrics["audioClippedPercent"] = audioPass.samples > 0
                    ? Double(audioPass.clipped) / Double(audioPass.samples) * 100
                    : 0
                metrics["audioLongestSilence"] = audioPass.longestInternalSilence

                if audioPass.failed {
                    issues.append(AnalysisIssue(
                        severity: light ? .warning : .error,
                        code: light ? "audio_start_failed" : "audio_decode_failed",
                        message: light
                            ? "No se pudo leer el primer bloque de audio: \(audioPass.failureMessage ?? "error desconocido")."
                            : "Error al decodificar el audio: \(audioPass.failureMessage ?? "error desconocido")."
                    ))
                } else if audioPass.samples == 0 {
                    issues.append(AnalysisIssue(
                        severity: light ? .warning : .error,
                        code: "audio_empty",
                        message: "La pista de audio existe pero no contiene muestras decodificables."
                    ))
                } else if !light {
                    let secondsAudio = Double(audioPass.samples) / 44100.0
                    let clippedPercent = Double(audioPass.clipped) / Double(audioPass.samples) * 100
                    if clippedPercent > 0.1 {
                        issues.append(AnalysisIssue(
                            severity: .warning,
                            code: "audio_clipping",
                            message: String(format: "Audio saturado (clipping) en el %.3f %% de las muestras; puede haber distorsión.", clippedPercent)
                        ))
                    }
                    let silenceLimit: Double = (level == .strict) ? 0.5 : 2.0
                    if audioPass.longestInternalSilence > silenceLimit {
                        issues.append(AnalysisIssue(
                            severity: .warning,
                            code: "audio_silence",
                            message: String(format: "Silencio interno de %.2f s dentro del audio (posible corte o pista dañada).", audioPass.longestInternalSilence)
                        ))
                    }
                    if audioPass.peak < 0.0005 {
                        issues.append(AnalysisIssue(
                            severity: .warning,
                            code: "audio_all_silence",
                            message: "La pista de audio está en silencio casi total."
                        ))
                    }
                    metrics["audioSecondsAnalyzed"] = secondsAudio
                }

                if level == .strict && !audioPass.failed && audioPass.samples > 0 {
                    let secondsAudio = Double(audioPass.samples) / 44100.0
                    metrics["audioClicks"] = Double(audioPass.clicks)
                    metrics["audioDcOffset"] = audioPass.dcOffset
                    let clickRate = secondsAudio > 0 ? Double(audioPass.clicks) / secondsAudio : 0
                    if audioPass.clicks > 10 && clickRate > 4 {
                        issues.append(AnalysisIssue(
                            severity: .warning,
                            code: "audio_clicks",
                            message: "Se detectaron \(audioPass.clicks) discontinuidades bruscas (clics) en el audio."
                        ))
                    }
                    if abs(audioPass.dcOffset) > 0.02 {
                        issues.append(AnalysisIssue(
                            severity: .warning,
                            code: "audio_dc_offset",
                            message: String(format: "El audio tiene un offset DC de %.3f.", audioPass.dcOffset)
                        ))
                    }
                    // Desfase audio/video
                    if let videoStart = videoRange?.start.seconds,
                       let audioStart = audioRange?.start.seconds,
                       videoStart.isFinite, audioStart.isFinite {
                        let offsetMs = abs(audioStart - videoStart) * 1000
                        metrics["avSyncOffsetMs"] = offsetMs
                        if offsetMs > 250 {
                            issues.append(AnalysisIssue(
                                severity: .warning,
                                code: "av_sync",
                                message: String(format: "Desfase de audio y video de %.0f ms.", offsetMs)
                            ))
                        }
                    }
                    if let videoDuration = videoRange?.duration.seconds,
                       videoDuration.isFinite, videoDuration > 0 {
                        let delta = abs(videoDuration - secondsAudio)
                        metrics["avDurationDelta"] = delta
                        if delta > 1.0 {
                            issues.append(AnalysisIssue(
                                severity: .warning,
                                code: "av_duration_mismatch",
                                message: String(format: "El audio dura %.2f s y el video %.2f s.", secondsAudio, videoDuration)
                            ))
                        }
                    }
                }
            } else {
                // Sin pista de audio: no es un error en videos mudos.
                metrics["audioTracks"] = 0
            }
        } catch {
            issues.append(AnalysisIssue(
                severity: .error,
                code: "video_unreadable",
                message: "No se pudo abrir el video: \(error.localizedDescription)"
            ))
        }

        return (issues, metrics)
    }

    // MARK: - Lectura de video

    private struct VideoPass {
        var samples = 0
        var frames = 0
        var bytes: Int64 = 0
        var invalidBuffers = 0
        var firstDTS = Double.nan
        var lastDTS = Double.nan
        var maxGap = 0.0
        var nonMonotonic = 0
        var failed = false
        var failureMessage: String?
        var completed = false
    }

    private static func readVideoTrack(asset: AVAsset, track: AVAssetTrack, full: Bool) -> VideoPass {
        var result = VideoPass()
        do {
            let reader = try AVAssetReader(asset: asset)
            let settings: [String: Any]? = full
                ? [kCVPixelBufferPixelFormatTypeKey as String: Int(kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange)]
                : nil
            let output = AVAssetReaderTrackOutput(track: track, outputSettings: settings)
            output.alwaysCopiesSampleData = false
            guard reader.canAdd(output) else {
                result.failed = true
                result.failureMessage = "No se pudo configurar el lector de video."
                return result
            }
            reader.add(output)
            guard reader.startReading() else {
                result.failed = true
                result.failureMessage = reader.error?.localizedDescription ?? "No se pudo iniciar la lectura del video."
                return result
            }

            while let sample = output.copyNextSampleBuffer() {
                let dts = CMTimeGetSeconds(CMSampleBufferGetDecodeTimeStamp(sample))
                if dts.isFinite {
                    if result.firstDTS.isNaN {
                        result.firstDTS = dts
                    } else if !result.lastDTS.isNaN {
                        let delta = dts - result.lastDTS
                        if delta < -0.0005 {
                            result.nonMonotonic += 1
                        } else if delta > result.maxGap {
                            result.maxGap = delta
                        }
                    }
                    result.lastDTS = dts
                }

                result.samples += 1
                if full {
                    result.frames += 1
                    if let imageBuffer = CMSampleBufferGetImageBuffer(sample) {
                        let width = CVPixelBufferGetWidth(imageBuffer)
                        let height = CVPixelBufferGetHeight(imageBuffer)
                        let bytesPerRow = CVPixelBufferGetBytesPerRow(imageBuffer)
                        if width <= 0 || height <= 0 {
                            result.invalidBuffers += 1
                        } else {
                            result.bytes += Int64(bytesPerRow) * Int64(height)
                        }
                    } else {
                        result.invalidBuffers += 1
                    }
                } else {
                    break // modo ligero: solo el primer bloque
                }
            }

            result.completed = reader.status == .completed
            if reader.status == .failed {
                result.failed = true
                result.failureMessage = reader.error?.localizedDescription ?? "Error desconocido al leer el video."
            }
            reader.cancelReading()
        } catch {
            result.failed = true
            result.failureMessage = error.localizedDescription
        }
        return result
    }

    // MARK: - Lectura de audio

    private struct AudioPass {
        var samples: Int64 = 0
        var peak: Double = 0
        var sumSquares: Double = 0
        var sum: Double = 0
        var clipped: Int64 = 0
        var clicks: Int64 = 0
        var longestInternalSilence: Double = 0
        var failed = false
        var failureMessage: String?
        var completed = false

        var rms: Double {
            samples > 0 ? (sumSquares / Double(samples)).squareRoot() : 0
        }
        var dcOffset: Double {
            samples > 0 ? sum / Double(samples) : 0
        }
    }

    private static func readAudioTrack(asset: AVAsset, track: AVAssetTrack, full: Bool) -> AudioPass {
        var result = AudioPass()
        do {
            let reader = try AVAssetReader(asset: asset)
            let settings: [String: Any] = [
                AVFormatIDKey: kAudioFormatLinearPCM,
                AVSampleRateKey: 44100.0,
                AVNumberOfChannelsKey: 1,
                AVLinearPCMBitDepthKey: 16,
                AVLinearPCMIsFloatKey: false,
                AVLinearPCMIsBigEndianKey: false,
                AVLinearPCMIsNonInterleaved: false,
            ]
            let output = AVAssetReaderTrackOutput(track: track, outputSettings: settings)
            output.alwaysCopiesSampleData = false
            guard reader.canAdd(output) else {
                result.failed = true
                result.failureMessage = "No se pudo configurar el lector de audio."
                return result
            }
            reader.add(output)
            guard reader.startReading() else {
                result.failed = true
                result.failureMessage = reader.error?.localizedDescription ?? "No se pudo iniciar la lectura del audio."
                return result
            }

            var previous: Double = 0
            var blockSum = 0.0
            var blockCount = 0
            var silentBlocksRun = 0
            var sawNonSilentBlock = false
            var pendingInternalSilence = 0.0

            func flushBlock() {
                guard blockCount > 0 else { return }
                let blockRms = (blockSum / Double(blockCount)).squareRoot()
                if blockRms < silenceThreshold {
                    silentBlocksRun += 1
                } else {
                    if sawNonSilentBlock && silentBlocksRun > 0 {
                        pendingInternalSilence = max(pendingInternalSilence, Double(silentBlocksRun * blockSamples) / 44100.0)
                    }
                    silentBlocksRun = 0
                    sawNonSilentBlock = true
                }
                blockSum = 0
                blockCount = 0
            }

            while let sample = output.copyNextSampleBuffer() {
                if let blockBuffer = CMSampleBufferGetDataBuffer(sample) {
                    let length = CMBlockBufferGetDataLength(blockBuffer)
                    if length >= 2 {
                        var raw = [Int16](repeating: 0, count: length / 2)
                        let dataLength = raw.count * 2
                        let status = raw.withUnsafeMutableBytes { buffer -> OSStatus in
                            guard let base = buffer.baseAddress else { return -1 }
                            return CMBlockBufferCopyDataBytes(blockBuffer, atOffset: 0, dataLength: dataLength, destination: base)
                        }
                        if status == noErr {
                            for value in raw {
                                let x = Double(value) / 32768.0
                                let magnitude = abs(x)
                                if magnitude > result.peak { result.peak = magnitude }
                                result.sumSquares += x * x
                                result.sum += x
                                if magnitude >= 0.9995 { result.clipped += 1 }
                                // Clic: discontinuidad brusca respecto a la muestra anterior.
                                if abs(x - previous) > 0.70 {
                                    result.clicks += 1
                                }
                                previous = x
                                blockSum += x * x
                                blockCount += 1
                                if blockCount >= blockSamples {
                                    flushBlock()
                                }
                            }
                            result.samples += Int64(raw.count)
                        }
                    }
                }
                if !full {
                    break // modo ligero: solo el primer bloque de audio
                }
            }
            // Cierre: los bloques en silencio al final NO cuentan como silencio interno.
            if full {
                if !sawNonSilentBlock && silentBlocksRun > 0 {
                    // Todo el audio es silencio: no es "silencio interno".
                    pendingInternalSilence = 0
                }
                result.longestInternalSilence = pendingInternalSilence
            }

            result.completed = reader.status == .completed
            if reader.status == .failed {
                result.failed = true
                result.failureMessage = reader.error?.localizedDescription ?? "Error desconocido al leer el audio."
            }
            reader.cancelReading()
        } catch {
            result.failed = true
            result.failureMessage = error.localizedDescription
        }
        return result
    }
}
