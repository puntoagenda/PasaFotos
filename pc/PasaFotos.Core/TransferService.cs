using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;

namespace PasaFotos.Core;

public enum TransferStage
{
    Queued,
    Preparing,
    Analyzing,
    Downloading,
    Verifying,
    Completed,
    SkippedDamaged,
    Failed,
    Canceled,
}

public sealed record TransferProgress
{
    public TransferStage Stage { get; init; }
    public double Fraction { get; init; }
    public long BytesDone { get; init; }
    public long BytesTotal { get; init; }
    public string Message { get; init; } = "";
}

public sealed record TransferResult
{
    public string AssetId { get; init; } = "";
    public string AssetName { get; init; } = "";
    public string? FinalPath { get; init; }
    public TransferStage Stage { get; init; }
    public int Attempts { get; init; }
    public int Resumes { get; init; }
    public AnalysisReport? Report { get; init; }
    public string? Error { get; init; }
    public long Bytes { get; init; }
    public TimeSpan Elapsed { get; init; }

    public bool Retried => Attempts > 1 || Resumes > 0;
    public bool IsSuccess => Stage == TransferStage.Completed;
}

public sealed class TransferOptions
{
    public AnalysisLevel Level { get; init; } = AnalysisLevel.Normal;
    /// <summary>Ejecuta /analyze en el iPhone antes de descargar.</summary>
    public bool AnalyzeBeforeTransfer { get; init; } = true;
    /// <summary>Si el análisis encuentra errores, no se descarga el archivo.</summary>
    public bool SkipDamaged { get; init; } = true;
    /// <summary>Intentos completos ante un SHA-256 que no coincide o un corte de red largo.</summary>
    public int MaxAttempts { get; init; } = 3;
    /// <summary>Reanudaciones por Range dentro de un mismo intento.</summary>
    public int MaxResumes { get; init; } = 6;
    public bool DeleteRemoteCacheAfter { get; init; } = true;
}

/// <summary>El archivo del iPhone cambió respecto a lo que devolvió /prepare.</summary>
internal sealed class ContentChangedException : Exception
{
    public ContentChangedException() : base("El archivo en el iPhone cambió desde que se preparó.") { }
}

/// <summary>
/// Descarga un archivo del iPhone con reanudación por Range, verifica su
/// integridad (tamaño + SHA-256) y reintenta automáticamente si falla.
/// </summary>
public sealed class TransferService
{
    private readonly PhoneClient _client;
    private readonly string _destinationDirectory;
    private readonly TransferOptions _options;
    private readonly Action<string> _log;

    public TransferService(PhoneClient client, string destinationDirectory, TransferOptions options, Action<string>? log = null)
    {
        _client = client;
        _destinationDirectory = destinationDirectory;
        _options = options;
        _log = log ?? (_ => { });
    }

    public string DestinationDirectory => _destinationDirectory;

    public async Task<TransferResult> TransferAsync(AssetSummary asset, IProgress<TransferProgress>? progress, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var attempts = 0;
        var resumes = 0;
        var displayName = asset.Name;

        void Report(TransferStage stage, double fraction, long done, long total, string message)
        {
            progress?.Report(new TransferProgress
            {
                Stage = stage,
                Fraction = fraction,
                BytesDone = done,
                BytesTotal = total,
                Message = message,
            });
        }

        try
        {
            Directory.CreateDirectory(_destinationDirectory);

            Report(TransferStage.Preparing, 0, 0, 0, "Preparando en el iPhone…");
            var prepared = await _client.PrepareAsync(asset.Id, ct).ConfigureAwait(false);
            displayName = prepared.Name;
            if (prepared.Size <= 0)
            {
                throw new PhoneException("El archivo está vacío (0 bytes) en el iPhone.");
            }
            if (string.IsNullOrWhiteSpace(prepared.Sha256) || prepared.Sha256.Length != 64)
            {
                throw new PhoneException("El iPhone no devolvió un SHA-256 válido para el archivo.");
            }

            AnalysisReport? report = null;
            if (_options.AnalyzeBeforeTransfer)
            {
                Report(TransferStage.Analyzing, 0, 0, prepared.Size, $"Analizando ({_options.Level.ToSpanish()})…");
                report = await _client.AnalyzeAsync(asset.Id, _options.Level, ct).ConfigureAwait(false);
                _log($"Análisis {_options.Level.ToSpanish()} de {prepared.Name}: salud {report.Health}/100, {report.ErrorCount} error(es), {report.WarningCount} aviso(s).");
                if (!report.Passed)
                {
                    var detail = string.Join("; ", report.Issues.Where(i => i.Severity == "error").Select(i => i.Message));
                    _log($"⚠ {prepared.Name}: dañado ({detail}).");
                    if (_options.SkipDamaged)
                    {
                        Report(TransferStage.SkippedDamaged, 0, 0, prepared.Size, "Omitido: dañado");
                        return new TransferResult
                        {
                            AssetId = asset.Id,
                            AssetName = prepared.Name,
                            Stage = TransferStage.SkippedDamaged,
                            Report = report,
                            Error = "El análisis detectó errores; archivo omitido.",
                            Elapsed = sw.Elapsed,
                        };
                    }
                }
                if (!string.IsNullOrEmpty(report.Sha256) &&
                    !string.Equals(report.Sha256, prepared.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    prepared = await _client.PrepareAsync(asset.Id, ct).ConfigureAwait(false);
                    displayName = prepared.Name;
                }
            }

            var finalPath = BuildDestinationPath(prepared.Name);
            var partPath = finalPath + ".part";
            string? lastError = null;
            DeleteIfExists(partPath);

            for (attempts = 1; attempts <= _options.MaxAttempts; attempts++)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    if (attempts > 1)
                    {
                        // Reintento completo: refrescamos la información del iPhone antes de volver a empezar.
                        prepared = await _client.PrepareAsync(asset.Id, ct).ConfigureAwait(false);
                        displayName = prepared.Name;
                        finalPath = BuildDestinationPath(prepared.Name);
                        partPath = finalPath + ".part";
                    }

                    DeleteIfExists(partPath);
                    var written = await DownloadToPartAsync(asset.Id, prepared, partPath, progress, ct, () => resumes++).ConfigureAwait(false);

                    Report(TransferStage.Verifying, 1, written, prepared.Size, "Verificando integridad (SHA-256)…");
                    var actualSize = new FileInfo(partPath).Length;
                    var actualSha = await ComputeSha256Async(partPath, ct).ConfigureAwait(false);

                    if (actualSize == prepared.Size && string.Equals(actualSha, prepared.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        if (File.Exists(finalPath))
                        {
                            finalPath = BuildUniquePath(finalPath);
                        }
                        File.Move(partPath, finalPath);
                        Report(TransferStage.Completed, 1, written, prepared.Size, "Completado");
                        _log($"✔ {prepared.Name} ({Format.Bytes(written)}, SHA-256 verificado, intento {attempts}{(resumes > 0 ? $", {resumes} reanudación(es)" : "")}).");
                        if (_options.DeleteRemoteCacheAfter)
                        {
                            await _client.DeleteCacheAsync(asset.Id, CancellationToken.None).ConfigureAwait(false);
                        }
                        return new TransferResult
                        {
                            AssetId = asset.Id,
                            AssetName = prepared.Name,
                            FinalPath = finalPath,
                            Stage = TransferStage.Completed,
                            Attempts = attempts,
                            Resumes = resumes,
                            Report = report,
                            Bytes = written,
                            Elapsed = sw.Elapsed,
                        };
                    }

                    lastError = $"La verificación falló: SHA-256 esperado {Short(prepared.Sha256)} y obtenido {Short(actualSha)} (tamaño {actualSize}/{prepared.Size}).";
                    _log($"✘ {prepared.Name}: {lastError} Intento {attempts}/{_options.MaxAttempts}.");
                    DeleteIfExists(partPath);
                }
                catch (ContentChangedException ex)
                {
                    lastError = ex.Message;
                    _log($"↻ {displayName}: {ex.Message} Se reintenta…");
                    DeleteIfExists(partPath);
                }
                catch (TransientPhoneException ex)
                {
                    lastError = ex.Message;
                    _log($"↻ {displayName}: {ex.Message} Intento {attempts}/{_options.MaxAttempts}.");
                    DeleteIfExists(partPath);
                }
            }

            Report(TransferStage.Failed, 0, 0, 0, "Error: no se pudo verificar el archivo");
            return new TransferResult
            {
                AssetId = asset.Id,
                AssetName = displayName,
                Stage = TransferStage.Failed,
                Attempts = attempts - 1,
                Resumes = resumes,
                Report = report,
                Error = lastError ?? "No se pudo transferir el archivo.",
                Elapsed = sw.Elapsed,
            };
        }
        catch (OperationCanceledException)
        {
            return new TransferResult
            {
                AssetId = asset.Id,
                AssetName = displayName,
                Stage = TransferStage.Canceled,
                Attempts = attempts,
                Resumes = resumes,
                Error = "Cancelado.",
                Elapsed = sw.Elapsed,
            };
        }
        catch (PhoneException ex)
        {
            _log($"✘ {displayName}: {ex.Message}");
            return new TransferResult
            {
                AssetId = asset.Id,
                AssetName = displayName,
                Stage = TransferStage.Failed,
                Attempts = attempts,
                Resumes = resumes,
                Error = ex.Message,
                Elapsed = sw.Elapsed,
            };
        }
    }

    /// <summary>
    /// Descarga al archivo .part reanudando con Range tras cortes de red.
    /// Lanza ContentChangedException si el contenido del iPhone ya no coincide.
    /// </summary>
    private async Task<long> DownloadToPartAsync(
        string id,
        PrepareResponse prepared,
        string partPath,
        IProgress<TransferProgress>? progress,
        CancellationToken ct,
        Action onResume)
    {
        var resumesLeft = _options.MaxResumes;
        var networkFailures = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            long existing = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
            if (existing > prepared.Size)
            {
                DeleteIfExists(partPath);
                existing = 0;
            }
            if (existing == prepared.Size)
            {
                return existing; // ya está completo en disco; solo falta verificar
            }

            try
            {
                using var handle = await _client.OpenDownloadAsync(id, existing, ct).ConfigureAwait(false);
                if (handle.RangeNotSatisfiable)
                {
                    DeleteIfExists(partPath);
                    existing = 0;
                    continue;
                }
                if (handle.ServerSha256 is not null &&
                    !string.Equals(handle.ServerSha256, prepared.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ContentChangedException();
                }

                var append = existing > 0 && handle.StartOffset == existing;
                if (!append)
                {
                    existing = 0; // el servidor ignoró el Range (200) o mandó otro offset: sobrescribimos
                }

                using var file = new FileStream(
                    partPath,
                    append ? FileMode.Append : FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    256 * 1024,
                    useAsync: true);

                var buffer = ArrayPool<byte>.Shared.Rent(256 * 1024);
                try
                {
                    long done = existing;
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        int read;
                        try
                        {
                            read = await handle.Stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex) when (ex is IOException or HttpRequestException or ObjectDisposedException)
                        {
                            throw new TransientPhoneException($"Corte de red durante la descarga: {ex.Message}", ex);
                        }
                        if (read <= 0)
                        {
                            break;
                        }
                        await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        done += read;
                        progress?.Report(new TransferProgress
                        {
                            Stage = TransferStage.Downloading,
                            Fraction = prepared.Size > 0 ? Math.Min(1.0, (double)done / prepared.Size) : 0,
                            BytesDone = done,
                            BytesTotal = prepared.Size,
                            Message = "Descargando…",
                        });
                    }
                    await file.FlushAsync(ct).ConfigureAwait(false);

                    if (done < prepared.Size)
                    {
                        throw new TransientPhoneException($"La descarga se cortó antes de tiempo ({done}/{prepared.Size} bytes).");
                    }
                    return done;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
            catch (TransientPhoneException)
            {
                networkFailures++;
                if (resumesLeft <= 0)
                {
                    throw;
                }
                resumesLeft--;
                onResume();
                await Task.Delay(Math.Min(2000, 250 * networkFailures), ct).ConfigureAwait(false);
                // Si no hay datos parciales, se reintenta desde el principio (no hay nada que reanudar).
            }
        }
    }

    // MARK: - Utilidades

    private string BuildDestinationPath(string originalName)
    {
        var normalized = originalName.Replace('\\', '/');
        var lastSlash = normalized.LastIndexOf('/');
        var name = lastSlash >= 0 ? normalized[(lastSlash + 1)..] : normalized;
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..")
        {
            name = "archivo.bin";
        }
        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(invalid, '_');
        }
        name = name.Trim().TrimEnd('.');
        if (name.Length == 0)
        {
            name = "archivo.bin";
        }
        if (name.Length > 180)
        {
            name = name[..180];
        }
        return Path.Combine(_destinationDirectory, name);
    }

    private static string BuildUniquePath(string path)
    {
        var directory = Path.GetDirectoryName(path) ?? ".";
        var stem = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        for (var i = 1; i < 10000; i++)
        {
            var candidate = Path.Combine(directory, $"{stem} ({i}){extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
        return Path.Combine(directory, $"{stem} ({Guid.NewGuid():N}){extension}");
    }

    private static void DeleteIfExists(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>SHA-256 de un archivo, en minúsculas y hexadecimal.</summary>
    public static async Task<string> ComputeSha256Async(string path, CancellationToken ct = default)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string Short(string? sha) => string.IsNullOrEmpty(sha) ? "(vacío)" : sha[..Math.Min(12, sha.Length)] + "…";
}

public static class Format
{
    public static string Bytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : $"{value:0.0} {units[unit]}";
    }

    public static string Duration(double? seconds)
    {
        if (seconds is null or <= 0)
        {
            return "";
        }
        var total = TimeSpan.FromSeconds(seconds.Value);
        return total.TotalHours >= 1 ? $"{(int)total.TotalHours}:{total.Minutes:00}:{total.Seconds:00}" : $"{total.Minutes}:{total.Seconds:00}";
    }

    public static string Date(string? iso)
    {
        if (string.IsNullOrEmpty(iso))
        {
            return "";
        }
        return DateTimeOffset.TryParse(iso, out var parsed) ? parsed.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : iso;
    }
}
