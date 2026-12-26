using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PasaFotos.Core;

public sealed record UsbScanResult(IReadOnlyList<UsbConnection> Connections, string? Note);

/// <summary>
/// Conexión por cable USB usando libimobiledevice:
///   idevice_id -l              → lista los UDID de iPhones conectados
///   iproxy -u UDID local remoto → redirige un puerto local al puerto de la app iOS
/// La app iOS escucha en 8765..8776, así que se prueban esos puertos.
/// </summary>
public static class UsbBridge
{
    private static readonly string[] ExeExtensions = OperatingSystem.IsWindows() ? [".exe", ""] : [""];

    public static string? FindTool(string baseName)
    {
        var directories = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "tools", "usb"),
            AppContext.BaseDirectory,
            Path.Combine(AppContext.BaseDirectory, "tools"),
        };
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        directories.AddRange(path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));

        foreach (var directory in directories)
        {
            foreach (var extension in ExeExtensions)
            {
                try
                {
                    var candidate = Path.Combine(directory, baseName + extension);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch (Exception)
                {
                }
            }
        }
        return null;
    }

    public static async Task<UsbScanResult> FindUsbDevicesAsync(CancellationToken ct = default)
    {
        var connections = new List<UsbConnection>();
        var ideviceId = FindTool("idevice_id");
        var iproxy = FindTool("iproxy");
        if (ideviceId is null || iproxy is null)
        {
            return new UsbScanResult(
                connections,
                "Para usar el cable USB, copia idevice_id.exe e iproxy.exe (libimobiledevice) en la carpeta «tools\\usb» junto a PasaFotosPC.exe, con el controlador de Apple instalado (iTunes o «Dispositivos de Apple»).");
        }

        var listing = await RunAsync(ideviceId, ["-l"], TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
        if (listing.ExitCode != 0)
        {
            var detail = FirstLine(listing.StdErr);
            return new UsbScanResult(connections, $"No se pudieron listar los dispositivos USB ({detail ?? "error de idevice_id"}). ¿Está instalado el controlador de Apple y desbloqueado el iPhone?");
        }

        var udids = (listing.StdOut ?? "")
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.Length >= 8 && !line.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .ToList();

        if (udids.Count == 0)
        {
            return new UsbScanResult(connections, "No hay ningún iPhone conectado por USB (o está bloqueado). Desbloquéalo, confía en el PC e inténtalo de nuevo.");
        }

        foreach (var udid in udids)
        {
            ct.ThrowIfCancellationRequested();
            var connected = await ConnectToUsbDeviceAsync(iproxy, udid, ct).ConfigureAwait(false);
            if (connected is not null)
            {
                connections.Add(connected);
            }
        }

        string? note = connections.Count == 0 && udids.Count > 0
            ? "Hay iPhone(s) por USB, pero no respondieron en los puertos 8765-8776. ¿Está PasaFotos abierta con el servidor iniciado y el iPhone desbloqueado?"
            : null;
        return new UsbScanResult(connections, note);
    }

    private static async Task<UsbConnection?> ConnectToUsbDeviceAsync(string iproxy, string udid, CancellationToken ct)
    {
        for (var i = 0; i < Protocol.PortAttempts; i++)
        {
            ct.ThrowIfCancellationRequested();
            var devicePort = Protocol.DefaultPort + i;
            var localPort = GetFreePort();

            var process = TryStartIproxy(iproxy, udid, localPort, devicePort);
            if (process is null)
            {
                continue;
            }

            try
            {
                // Esperar a que iproxy abra el puerto local y la app responda.
                PhoneInfo? info = null;
                for (var attempt = 0; attempt < 4 && info is null; attempt++)
                {
                    await Task.Delay(attempt == 0 ? 350 : 250, ct).ConfigureAwait(false);
                    if (process.HasExited)
                    {
                        break;
                    }
                    info = await PhoneClient.TryFetchInfoAsync(new Uri($"http://127.0.0.1:{localPort}/"), ct).ConfigureAwait(false);
                }

                if (info is null)
                {
                    KillQuietly(process);
                    continue;
                }

                var client = new PhoneClient(new Uri($"http://127.0.0.1:{localPort}/"), info, "USB");
                return new UsbConnection(process, client, udid);
            }
            catch (OperationCanceledException)
            {
                KillQuietly(process);
                throw;
            }
            catch (Exception)
            {
                KillQuietly(process);
            }
        }
        return null;
    }

    /// <summary>
    /// Lanza iproxy. Las versiones nuevas usan «LOCAL:REMOTO»; las antiguas,
    /// dos argumentos posicionales. Se prueba primero la sintaxis moderna.
    /// </summary>
    private static Process? TryStartIproxy(string iproxy, string udid, int localPort, int devicePort)
    {
        var modern = StartIproxyProcess(iproxy, ["-u", udid, $"{localPort}:{devicePort}"]);
        if (modern is not null)
        {
            // Si el proceso sigue vivo tras un instante, la sintaxis es válida.
            Thread.Sleep(150);
            if (!modern.HasExited)
            {
                return modern;
            }
            modern.Dispose();
        }
        // Volver a intentar con la sintaxis antigua (dos argumentos posicionales).
        var legacy = StartIproxyProcess(iproxy, ["-u", udid, localPort.ToString(), devicePort.ToString()]);
        if (legacy is null)
        {
            return null;
        }
        Thread.Sleep(150);
        if (legacy.HasExited && legacy.ExitCode != 0)
        {
            legacy.Dispose();
            return null;
        }
        return legacy;
    }

    private static Process? StartIproxyProcess(string iproxy, string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(iproxy)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = false,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }
            var process = new Process { StartInfo = psi };
            process.OutputDataReceived += (_, _) => { };
            process.ErrorDataReceived += (_, _) => { };
            if (!process.Start())
            {
                process.Dispose();
                return null;
            }
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return process;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static void KillQuietly(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception)
        {
        }
        process.Dispose();
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(string exe, IEnumerable<string> args, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }
            using var process = new Process { StartInfo = psi };
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    lock (stdout)
                    {
                        stdout.AppendLine(e.Data);
                    }
                }
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    lock (stderr)
                    {
                        stderr.AppendLine(e.Data);
                    }
                }
            };
            if (!process.Start())
            {
                return (-1, "", "No se pudo iniciar el proceso.");
            }
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                }
                return (-1, stdout.ToString(), stderr.ToString());
            }
            if (process.HasExited)
            {
                process.WaitForExit();
            }
            lock (stdout)
            {
                lock (stderr)
                {
                    return (process.HasExited ? process.ExitCode : -1, stdout.ToString(), stderr.ToString());
                }
            }
        }
        catch (Exception ex)
        {
            return (-1, "", ex.Message);
        }
    }

    private static string? FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        return text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
    }
}

/// <summary>Un iPhone conectado por USB y el proceso iproxy que le da vida.</summary>
public sealed class UsbConnection : IDisposable
{
    private readonly Process _iproxy;

    public PhoneClient Client { get; }
    public string Udid { get; }

    internal UsbConnection(Process iproxy, PhoneClient client, string udid)
    {
        _iproxy = iproxy;
        Client = client;
        Udid = udid;
    }

    public void Dispose()
    {
        try
        {
            if (!_iproxy.HasExited)
            {
                _iproxy.Kill(entireProcessTree: true);
            }
        }
        catch (Exception)
        {
        }
        try
        {
            _iproxy.Dispose();
        }
        catch (Exception)
        {
        }
        Client.Dispose();
    }
}
