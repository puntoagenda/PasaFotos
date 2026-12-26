using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PasaFotos.Core.Tests;

/// <summary>
/// iPhone simulado en localhost que implementa el mismo protocolo HTTP que la
/// app iOS. Permite simular cortes de red (truncado) y contenido corrupto.
/// </summary>
public sealed class MockPhoneServer : IDisposable
{
    public enum FaultMode
    {
        None,
        /// <summary>La primera descarga completa se corta a la mitad.</summary>
        TruncateOnce,
        /// <summary>La primera descarga completa entrega bytes alterados.</summary>
        CorruptOnce,
        /// <summary>El análisis devuelve un error (archivo dañado).</summary>
        Damaged,
    }

    public sealed class MockAsset
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required byte[] Data { get; init; }
        public bool IsVideo { get; init; }
        public FaultMode Fault { get; set; }
        public int DownloadCalls;
        public int FullDownloadCalls;
        public int AnalyzeCalls;
        public int PrepareCalls;

        public string Sha256 => Convert.ToHexString(SHA256.HashData(Data)).ToLowerInvariant();
        public string Kind => IsVideo ? "video" : "photo";
    }

    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public int Port { get; }
    public Uri BaseUri => new($"http://127.0.0.1:{Port}/");
    public List<MockAsset> Assets { get; } = new();
    public string DeviceName { get; set; } = "iPhone de prueba";
    public int AssetsCalls;

    public MockPhoneServer()
    {
        Port = GetFreePort();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        _loop = Task.Run(AcceptLoopAsync);
    }

    public MockAsset AddAsset(string id, string name, byte[] data, bool isVideo = false, FaultMode fault = FaultMode.None)
    {
        var asset = new MockAsset { Id = id, Name = name, Data = data, IsVideo = isVideo, Fault = fault };
        lock (Assets)
        {
            Assets.Add(asset);
        }
        return asset;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                break;
            }
            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        try
        {
            var request = context.Request;
            var path = request.Url?.AbsolutePath ?? "/";
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();

            if (request.HttpMethod == "GET" && parts is ["api", "info"])
            {
                await WriteJsonAsync(context.Response, 200, new Dictionary<string, object?>
                {
                    ["app"] = "PasaFotos",
                    ["version"] = "1.0.0",
                    ["proto"] = 1,
                    ["device"] = "iPhone (iOS 26.0)",
                    ["name"] = DeviceName,
                    ["port"] = Port,
                    ["background"] = "foreground-only",
                }).ConfigureAwait(false);
                return;
            }

            if (request.HttpMethod == "GET" && parts is ["api", "assets"])
            {
                Interlocked.Increment(ref AssetsCalls);
                var offset = int.TryParse(request.QueryString["offset"], out var o) ? o : 0;
                var limit = int.TryParse(request.QueryString["limit"], out var l) ? l : 200;
                var kind = request.QueryString["kind"];
                List<MockAsset> snapshot;
                lock (Assets)
                {
                    snapshot = Assets.Where(a => kind is null || a.Kind == kind).ToList();
                }
                var page = snapshot.Skip(offset).Take(limit).Select(a => new Dictionary<string, object?>
                {
                    ["id"] = a.Id,
                    ["name"] = a.Name,
                    ["kind"] = a.Kind,
                    ["createdAt"] = "2026-12-20T10:00:00Z",
                    ["width"] = 4032,
                    ["height"] = 3024,
                    ["duration"] = a.IsVideo ? 12.5 : null,
                    ["edited"] = false,
                    ["favorite"] = false,
                    ["size"] = null,
                }).ToList();
                await WriteJsonAsync(context.Response, 200, new Dictionary<string, object?>
                {
                    ["total"] = snapshot.Count,
                    ["offset"] = offset,
                    ["count"] = page.Count,
                    ["items"] = page,
                }).ConfigureAwait(false);
                return;
            }

            if (parts.Length == 4 && parts[0] == "api" && parts[1] == "assets")
            {
                var asset = Find(parts[2]);
                if (asset is null)
                {
                    await WriteJsonAsync(context.Response, 404, new { error = "El elemento ya no existe en la fototeca." }).ConfigureAwait(false);
                    return;
                }
                var action = parts[3];
                switch (action)
                {
                    case "prepare" when request.HttpMethod == "POST":
                        Interlocked.Increment(ref asset.PrepareCalls);
                        await WriteJsonAsync(context.Response, 200, PrepareDto(asset)).ConfigureAwait(false);
                        return;

                    case "meta" when request.HttpMethod == "GET":
                        await WriteJsonAsync(context.Response, 200, PrepareDto(asset)).ConfigureAwait(false);
                        return;

                    case "analyze" when request.HttpMethod == "POST":
                        Interlocked.Increment(ref asset.AnalyzeCalls);
                        string body;
                        using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
                        {
                            body = await reader.ReadToEndAsync().ConfigureAwait(false);
                        }
                        var level = "normal";
                        try
                        {
                            using var doc = JsonDocument.Parse(body);
                            level = doc.RootElement.GetProperty("level").GetString() ?? "normal";
                        }
                        catch (Exception)
                        {
                        }
                        var damaged = asset.Fault == FaultMode.Damaged;
                        await WriteJsonAsync(context.Response, 200, new Dictionary<string, object?>
                        {
                            ["id"] = asset.Id,
                            ["level"] = level,
                            ["kind"] = asset.Kind,
                            ["sha256"] = asset.Sha256,
                            ["size"] = asset.Data.Length,
                            ["passed"] = !damaged,
                            ["health"] = damaged ? 30 : 100,
                            ["issues"] = damaged
                                ? new object[] { new { severity = "error", code = "video_decode_failed", message = "Error al decodificar el video." } }
                                : Array.Empty<object>(),
                            ["metrics"] = new Dictionary<string, double> { ["duration"] = asset.IsVideo ? 12.5 : 0 },
                        }).ConfigureAwait(false);
                        return;

                    case "download" when request.HttpMethod == "GET":
                        await ServeDownloadAsync(context, asset).ConfigureAwait(false);
                        return;

                    case "cache" when request.HttpMethod == "DELETE":
                        context.Response.StatusCode = 204;
                        context.Response.Close();
                        return;
                }
            }

            await WriteJsonAsync(context.Response, 404, new { error = "Ruta no encontrada." }).ConfigureAwait(false);
        }
        catch (Exception)
        {
            try
            {
                context.Response.Abort();
            }
            catch (Exception)
            {
            }
        }
    }

    private MockAsset? Find(string id)
    {
        lock (Assets)
        {
            return Assets.FirstOrDefault(a => a.Id == id);
        }
    }

    private static Dictionary<string, object?> PrepareDto(MockAsset asset) => new()
    {
        ["id"] = asset.Id,
        ["name"] = asset.Name,
        ["kind"] = asset.Kind,
        ["size"] = asset.Data.Length,
        ["sha256"] = asset.Sha256,
        ["edited"] = false,
    };

    private static async Task WriteJsonAsync(HttpListenerResponse response, int status, object payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        response.StatusCode = status;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        response.Close();
    }

    private async Task ServeDownloadAsync(HttpListenerContext context, MockAsset asset)
    {
        var request = context.Request;
        var response = context.Response;
        Interlocked.Increment(ref asset.DownloadCalls);
        var data = asset.Data;

        long start = 0;
        long end = data.Length - 1;
        var isPartial = false;
        var rangeHeader = request.Headers["Range"];
        if (!string.IsNullOrEmpty(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            var spec = rangeHeader["bytes=".Length..].Split(',')[0].Trim();
            var pieces = spec.Split('-');
            if (pieces.Length == 2 && long.TryParse(pieces[0], out var from) && from >= 0)
            {
                start = from;
                isPartial = true;
                if (long.TryParse(pieces[1], out var to))
                {
                    end = Math.Min(to, data.Length - 1);
                }
            }
        }
        if (start >= data.Length)
        {
            response.StatusCode = 416;
            response.Headers["Content-Range"] = $"bytes */{data.Length}";
            response.ContentLength64 = 0;
            response.Close();
            return;
        }

        var length = end - start + 1;
        response.ContentType = "application/octet-stream";
        response.Headers["Accept-Ranges"] = "bytes";
        response.Headers["ETag"] = $"\"{asset.Sha256}\"";
        response.Headers["X-Content-SHA256"] = asset.Sha256;
        if (isPartial)
        {
            response.StatusCode = 206;
            response.Headers["Content-Range"] = $"bytes {start}-{end}/{data.Length}";
        }
        else
        {
            response.StatusCode = 200;
            Interlocked.Increment(ref asset.FullDownloadCalls);
        }
        response.ContentLength64 = length;

        // Fallo: primera descarga completa se corta a la mitad.
        if (!isPartial && asset.Fault == FaultMode.TruncateOnce && asset.FullDownloadCalls == 1)
        {
            var half = (int)(length / 2);
            await response.OutputStream.WriteAsync(data.AsMemory((int)start, half)).ConfigureAwait(false);
            await response.OutputStream.FlushAsync().ConfigureAwait(false);
            response.Abort();
            return;
        }

        // Fallo: primera descarga completa entrega bytes alterados.
        if (!isPartial && asset.Fault == FaultMode.CorruptOnce && asset.FullDownloadCalls == 1)
        {
            var corrupted = (byte[])data.Clone();
            corrupted[corrupted.Length / 2] ^= 0xFF;
            await response.OutputStream.WriteAsync(corrupted).ConfigureAwait(false);
            response.Close();
            return;
        }

        await response.OutputStream.WriteAsync(data.AsMemory((int)start, (int)length)).ConfigureAwait(false);
        response.Close();
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _listener.Stop();
            _listener.Close();
        }
        catch (Exception)
        {
        }
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception)
        {
        }
        _cts.Dispose();
    }

    internal static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
