using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace PasaFotos.Core;

/// <summary>
/// Cliente HTTP del protocolo PasaFotos (app iOS ↔ app Windows).
/// Todas las rutas se resuelven contra la dirección base del iPhone.
/// </summary>
public sealed class PhoneClient : IDisposable
{
    private static readonly HttpClient ProbeHttp = CreateProbeClient();

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public Uri BaseUri { get; }
    public PhoneInfo Info { get; }
    /// <summary>"Wi-Fi", "USB" o "Manual".</summary>
    public string Source { get; }

    public PhoneClient(Uri baseUri, PhoneInfo info, string source, HttpClient? http = null)
    {
        BaseUri = EnsureTrailingSlash(baseUri);
        Info = info;
        Source = source;
        if (http is null)
        {
            var handler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(5),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
                AutomaticDecompression = DecompressionMethods.None,
            };
            _http = new HttpClient(handler)
            {
                BaseAddress = BaseUri,
                Timeout = Timeout.InfiniteTimeSpan, // los timeouts se controlan por petición
            };
            _ownsHttp = true;
        }
        else
        {
            _http = http;
            _ownsHttp = false;
        }
    }

    public static Uri EnsureTrailingSlash(Uri uri)
    {
        var text = uri.AbsoluteUri;
        return text.EndsWith('/') ? uri : new Uri(text + "/");
    }

    private static HttpClient CreateProbeClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(900),
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(15),
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(2500) };
    }

    /// <summary>Comprueba si en la dirección indicada hay un iPhone con PasaFotos.</summary>
    public static async Task<PhoneInfo?> TryFetchInfoAsync(Uri baseUri, CancellationToken ct = default)
    {
        try
        {
            var uri = new Uri(EnsureTrailingSlash(baseUri), "api/info");
            using var response = await ProbeHttp.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }
            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var info = JsonSerializer.Deserialize<PhoneInfo>(json, Protocol.JsonOptions);
            if (info is null || info.App != Protocol.AppName || info.Proto < 1)
            {
                return null;
            }
            return info;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Prueba varios puertos (8765..8776) en un host y devuelve el primero que responda.</summary>
    public static async Task<(Uri Uri, PhoneInfo Info)?> ProbeHostAsync(string host, CancellationToken ct = default)
    {
        for (var i = 0; i < Protocol.PortAttempts; i++)
        {
            var port = Protocol.DefaultPort + i;
            var candidate = new Uri($"http://{host}:{port}/");
            var info = await TryFetchInfoAsync(candidate, ct).ConfigureAwait(false);
            if (info is not null)
            {
                return (candidate, info);
            }
        }
        return null;
    }

    // MARK: - Endpoints

    public async Task<PhoneInfo> GetInfoAsync(CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Get, "api/info", null, ct, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<PhoneInfo>(json, Protocol.JsonOptions)
               ?? throw new PhoneException("Respuesta de /api/info inválida.");
    }

    public async Task<AssetListResponse> GetAssetsAsync(int offset = 0, int limit = 200, string? kind = null, CancellationToken ct = default)
    {
        var relative = $"api/assets?offset={offset}&limit={limit}";
        if (!string.IsNullOrEmpty(kind))
        {
            relative += $"&kind={Uri.EscapeDataString(kind)}";
        }
        using var response = await SendAsync(HttpMethod.Get, relative, null, ct, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<AssetListResponse>(json, Protocol.JsonOptions)
               ?? throw new PhoneException("Respuesta de listado inválida.");
    }

    public async Task<AssetListResponse> GetAllAssetsAsync(string? kind = null, CancellationToken ct = default)
    {
        const int pageSize = 500;
        var first = await GetAssetsAsync(0, pageSize, kind, ct).ConfigureAwait(false);
        var items = new List<AssetSummary>(first.Items);
        var offset = items.Count;
        while (items.Count < first.Total && first.Items.Count > 0)
        {
            var page = await GetAssetsAsync(offset, pageSize, kind, ct).ConfigureAwait(false);
            if (page.Items.Count == 0)
            {
                break;
            }
            items.AddRange(page.Items);
            offset += page.Items.Count;
        }
        return new AssetListResponse { Total = first.Total, Offset = 0, Count = items.Count, Items = items };
    }

    /// <summary>Exporta el original a la caché del iPhone (si no lo estaba) y devuelve tamaño y SHA-256.</summary>
    public async Task<PrepareResponse> PrepareAsync(string id, CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Post, $"api/assets/{EscapeId(id)}/prepare", null, ct, TimeSpan.FromMinutes(15)).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<PrepareResponse>(json, Protocol.JsonOptions)
               ?? throw new PhoneException("Respuesta de /prepare inválida.");
    }

    /// <summary>Metadatos del archivo si ya está en la caché del iPhone; null si aún no (409).</summary>
    public async Task<PrepareResponse?> TryGetMetaAsync(string id, CancellationToken ct = default)
    {
        try
        {
            using var response = await SendAsync(HttpMethod.Get, $"api/assets/{EscapeId(id)}/meta", null, ct, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize<PrepareResponse>(json, Protocol.JsonOptions);
        }
        catch (PhoneException ex) when (ex.StatusCode == 409)
        {
            return null;
        }
    }

    public async Task<AnalysisReport> AnalyzeAsync(string id, AnalysisLevel level, CancellationToken ct = default)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, string> { ["level"] = level.ToWire() });
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await SendAsync(HttpMethod.Post, $"api/assets/{EscapeId(id)}/analyze", content, ct, TimeSpan.FromMinutes(15)).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<AnalysisReport>(json, Protocol.JsonOptions)
               ?? throw new PhoneException("Respuesta de /analyze inválida.");
    }

    public async Task DeleteCacheAsync(string id, CancellationToken ct = default)
    {
        try
        {
            using var response = await SendAsync(HttpMethod.Delete, $"api/assets/{EscapeId(id)}/cache", null, ct, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (PhoneException)
        {
            // La limpieza de caché es best-effort.
        }
        catch (TransientPhoneException)
        {
        }
    }

    /// <summary>Abre la descarga (con Range si fromOffset &gt; 0) sin leer el cuerpo todavía.</summary>
    public async Task<DownloadHandle> OpenDownloadAsync(string id, long fromOffset, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/assets/{EscapeId(id)}/download");
        if (fromOffset > 0)
        {
            request.Headers.Range = new RangeHeaderValue(fromOffset, null);
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            throw new TransientPhoneException($"Error de red: {ex.Message}", ex);
        }
        catch (IOException ex)
        {
            throw new TransientPhoneException($"Error de red: {ex.Message}", ex);
        }

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            response.Dispose();
            return DownloadHandle.NotSatisfiable();
        }

        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            var message = await ReadErrorAsync(response, ct).ConfigureAwait(false);
            response.Dispose();
            throw new PhoneException(message, status);
        }

        Stream stream;
        try
        {
            stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            response.Dispose();
            if (ex is OperationCanceledException)
            {
                throw;
            }
            throw new TransientPhoneException($"Error de red: {ex.Message}", ex);
        }

        var contentLength = response.Content.Headers.ContentLength ?? -1;
        long startOffset = 0;
        if (response.StatusCode == HttpStatusCode.PartialContent && response.Content.Headers.ContentRange?.From is long from)
        {
            startOffset = from;
        }
        string? serverSha = null;
        if (response.Headers.TryGetValues("X-Content-SHA256", out var shaValues))
        {
            serverSha = shaValues.FirstOrDefault();
        }
        return new DownloadHandle(response, stream, startOffset, contentLength, serverSha);
    }

    // MARK: - Internos

    private static string EscapeId(string id) => Uri.EscapeDataString(id);

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string relative, HttpContent? content, CancellationToken ct, TimeSpan? timeout)
    {
        using var request = new HttpRequestMessage(method, relative) { Content = content };
        CancellationTokenSource? timeoutCts = null;
        var token = ct;
        if (timeout is { } value)
        {
            timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(value);
            token = timeoutCts.Token;
        }

        try
        {
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return response;
            }
            var status = (int)response.StatusCode;
            var message = await ReadErrorAsync(response, token).ConfigureAwait(false);
            response.Dispose();
            throw new PhoneException(message, status);
        }
        catch (OperationCanceledException) when (timeoutCts is not null && !ct.IsCancellationRequested)
        {
            throw new TransientPhoneException("El iPhone tardó demasiado en responder (tiempo de espera agotado).");
        }
        catch (HttpRequestException ex)
        {
            throw new TransientPhoneException($"No se pudo conectar con el iPhone: {ex.Message}", ex);
        }
        catch (IOException ex)
        {
            throw new TransientPhoneException($"Error de red: {ex.Message}", ex);
        }
        finally
        {
            timeoutCts?.Dispose();
        }
    }

    private static async Task<string> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize<ErrorResponse>(text, Protocol.JsonOptions);
            if (!string.IsNullOrWhiteSpace(parsed?.Error))
            {
                return parsed.Error;
            }
        }
        catch (Exception)
        {
            // sin cuerpo JSON
        }
        return $"El iPhone respondió con el código {(int)response.StatusCode} ({response.ReasonPhrase}).";
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}

public sealed class DownloadHandle : IDisposable
{
    private readonly HttpResponseMessage? _response;

    public Stream Stream { get; }
    public long StartOffset { get; }
    public long ContentLength { get; }
    public bool RangeNotSatisfiable { get; }
    public string? ServerSha256 { get; }

    internal DownloadHandle(HttpResponseMessage? response, Stream stream, long startOffset, long contentLength, string? serverSha, bool rangeNotSatisfiable = false)
    {
        _response = response;
        Stream = stream;
        StartOffset = startOffset;
        ContentLength = contentLength;
        ServerSha256 = serverSha;
        RangeNotSatisfiable = rangeNotSatisfiable;
    }

    internal static DownloadHandle NotSatisfiable() =>
        new(null, Stream.Null, 0, 0, null, true);

    public void Dispose()
    {
        try
        {
            Stream.Dispose();
        }
        catch (Exception)
        {
        }
        _response?.Dispose();
    }
}
