using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PasaFotos.Core;

public sealed record FoundDevice(Uri BaseUri, PhoneInfo Info, string Source)
{
    public string DisplayLabel => $"{Info.Name}  ·  {Source}  ·  {BaseUri.Host}:{BaseUri.Port}";
}

/// <summary>
/// Descubrimiento de iPhones con PasaFotos en la red local.
/// No depende de mDNS: escanea las interfaces IPv4 activas (el /24 de cada
/// una) probando los puertos 8765..8776 de cada dirección.
/// </summary>
public static class Discovery
{
    public static async Task<List<FoundDevice>> FindWifiAsync(
        IProgress<string>? progress = null,
        Action<FoundDevice>? onFound = null,
        CancellationToken ct = default)
    {
        var hosts = GetCandidateHosts();
        if (hosts.Count == 0)
        {
            progress?.Report("No hay ninguna red IPv4 activa. Conecta el PC a la misma Wi-Fi que el iPhone o usa el cable USB.");
            return new List<FoundDevice>();
        }

        progress?.Report($"Explorando {hosts.Count} direcciones de la red local…");
        var results = new List<FoundDevice>();
        var seen = new HashSet<string>();
        using var gate = new SemaphoreSlim(64);
        var doneHosts = 0;

        var tasks = hosts.Select(async host =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                var found = await PhoneClient.ProbeHostAsync(host, ct).ConfigureAwait(false);
                if (found is { } ok)
                {
                    var device = new FoundDevice(ok.Uri, ok.Info, "Wi-Fi");
                    bool added;
                    lock (results)
                    {
                        added = seen.Add(device.BaseUri.AbsoluteUri);
                        if (added)
                        {
                            results.Add(device);
                        }
                    }
                    if (added)
                    {
                        onFound?.Invoke(device);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception)
            {
            }
            finally
            {
                gate.Release();
                var count = Interlocked.Increment(ref doneHosts);
                if (count % 32 == 0)
                {
                    progress?.Report($"Explorando la red local… {count}/{hosts.Count}");
                }
            }
        }).ToList();

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        return results.OrderBy(r => r.Info.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Hosts candidatos: el /24 de cada interfaz IPv4 activa (sin loopback).</summary>
    public static List<string> GetCandidateHosts()
    {
        var result = new List<string>();
        var seen = new HashSet<string>();
        foreach (var (own, addressBytes) in GetLocalIPv4Networks())
        {
            var prefix = new byte[] { addressBytes[0], addressBytes[1], addressBytes[2] };
            for (byte last = 1; last <= 254; last++)
            {
                var candidate = new IPAddress(new[] { prefix[0], prefix[1], prefix[2], last });
                var text = candidate.ToString();
                // No hace falta probar la propia IP ni evitar duplicados entre interfaces.
                if (text != own && seen.Add(text))
                {
                    result.Add(text);
                }
            }
        }
        return result;
    }

    private static IEnumerable<(string Own, byte[] Address)> GetLocalIPv4Networks()
    {
        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (Exception)
        {
            yield break;
        }

        foreach (var nic in interfaces)
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }
            IPInterfaceProperties properties;
            try
            {
                properties = nic.GetIPProperties();
            }
            catch (Exception)
            {
                continue;
            }
            foreach (var unicast in properties.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }
                var bytes = unicast.Address.GetAddressBytes();
                if (bytes.Length != 4)
                {
                    continue;
                }
                // Enlaces APIPA (169.254.x.x) no sirven para encontrar al iPhone.
                if (bytes[0] == 169 && bytes[1] == 254)
                {
                    continue;
                }
                if (IPAddress.IsLoopback(unicast.Address))
                {
                    continue;
                }
                yield return (unicast.Address.ToString(), bytes);
            }
        }
    }

    /// <summary>URLs de destino válidas a partir de lo que escriba el usuario (host, host:puerto o URL).</summary>
    public static bool TryParseManualAddress(string input, out string host, out int port)
    {
        host = "";
        port = Protocol.DefaultPort;
        var text = input.Trim();
        if (text.Length == 0)
        {
            return false;
        }
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "http://" + text;
        }
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            return false;
        }
        if (uri.Scheme != Uri.UriSchemeHttp)
        {
            return false;
        }
        host = uri.Host;
        // Sin puerto explícito, Uri devuelve el 80 por defecto: usar el puerto de PasaFotos.
        port = uri.IsDefaultPort ? Protocol.DefaultPort : uri.Port;
        return host.Length > 0;
    }
}
