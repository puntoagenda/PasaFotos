using System.Security.Cryptography;

namespace PasaFotos.Core.Tests;

internal static class Program
{
    private static int _failures;

    private static async Task<int> Main()
    {
        Console.WriteLine("Pruebas de PasaFotos.Core contra un iPhone simulado");
        Console.WriteLine("----------------------------------------------------");

        await Run("Direcciones manuales (URL, host:puerto, host)", TestManualAddress);
        await Run("Sondeo /api/info y listado paginado", TestProbeAndList);
        await Run("Transferencia correcta sin fallos", TestCleanTransfer);
        await Run("Archivo dañado detectado por el análisis → omitido", TestDamagedSkipped);
        await Run("Archivo dañado pero «no omitir» → se transfiere igualmente", TestDamagedNotSkipped);
        await Run("SHA-256 incorrecto una vez → reintento y éxito", TestCorruptRetry);
        await Run("Corte de red a mitad → reanudación con Range", TestResumeAfterCut);
        await Run("Nombre duplicado → « (1)»", TestDuplicateName);
        await Run("Elemento inexistente → fallo controlado", TestNotFound);
        await Run("Análisis desactivado → no se llama a /analyze", TestNoAnalysis);

        Console.WriteLine("----------------------------------------------------");
        Console.WriteLine(_failures == 0 ? "Todas las pruebas pasaron." : $"{_failures} prueba(s) fallaron.");
        return _failures == 0 ? 0 : 1;
    }

    private static async Task Run(string name, Func<Task> test)
    {
        try
        {
            await test().ConfigureAwait(false);
            Console.WriteLine($"PASS  {name}");
        }
        catch (Exception ex)
        {
            _failures++;
            Console.WriteLine($"FAIL  {name}: {ex.Message}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    private static byte[] RandomBytes(int size, int seed = 1)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static string NewTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "pasafotos-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        return path;
    }

    private static async Task<PhoneClient> ConnectAsync(MockPhoneServer server)
    {
        var info = await PhoneClient.TryFetchInfoAsync(server.BaseUri).ConfigureAwait(false);
        Assert(info is not null, "El sondeo de /api/info devolvió null.");
        Assert(info!.Name == server.DeviceName, $"Nombre inesperado del dispositivo: {info.Name}");
        return new PhoneClient(server.BaseUri, info, "Wi-Fi");
    }

    private static async Task TestManualAddress()
    {
        Assert(Discovery.TryParseManualAddress("192.168.1.50:8765", out var host, out var port) && host == "192.168.1.50" && port == 8765, "host:puerto");
        Assert(Discovery.TryParseManualAddress("http://192.168.1.50:8766/", out host, out port) && host == "192.168.1.50" && port == 8766, "URL");
        Assert(Discovery.TryParseManualAddress("mi-iphone.local", out host, out port) && host == "mi-iphone.local" && port == 8765, "host sin puerto");
        Assert(!Discovery.TryParseManualAddress("", out _, out _), "vacío debe fallar");
        Assert(!Discovery.TryParseManualAddress("https://192.168.1.50", out _, out _), "https debe fallar");
        await Task.CompletedTask;
    }

    private static async Task TestProbeAndList()
    {
        using var server = new MockPhoneServer();
        server.AddAsset("A/L0/001", "IMG_0001.HEIC", RandomBytes(1000, 1));
        server.AddAsset("A/L0/002", "IMG_0002.JPG", RandomBytes(2000, 2));
        server.AddAsset("A/L0/003", "VID_0003.MOV", RandomBytes(3000, 3), isVideo: true);

        using var client = await ConnectAsync(server);
        var firstPage = await client.GetAssetsAsync(0, 2).ConfigureAwait(false);
        Assert(firstPage.Total == 3 && firstPage.Items.Count == 2, $"Página inesperada: total={firstPage.Total} count={firstPage.Items.Count}");

        var all = await client.GetAllAssetsAsync().ConfigureAwait(false);
        Assert(all.Items.Count == 3, "GetAllAssetsAsync debería devolver 3 elementos");
        Assert(all.Items.Any(a => a.IsVideo && a.Id == "A/L0/003"), "Falta el video");
        Assert(all.Items.All(a => a.Size is null), "El tamaño debe ser null antes de preparar");

        var videos = await client.GetAllAssetsAsync("video").ConfigureAwait(false);
        Assert(videos.Items.Count == 1 && videos.Items[0].Id == "A/L0/003", "Filtro por tipo video incorrecto");

        // El id contiene "/" → debe viajar codificado en la ruta.
        var meta = await client.TryGetMetaAsync("A/L0/001").ConfigureAwait(false);
        Assert(meta is not null && meta.Name == "IMG_0001.HEIC" && meta.Size == 1000, "Metadatos incorrectos para id con '/'");
        Assert(meta!.Sha256 == Convert.ToHexString(SHA256.HashData(server.Assets[0].Data)).ToLowerInvariant(), "SHA-256 de prepare incorrecto");
    }

    private static async Task TestCleanTransfer()
    {
        using var server = new MockPhoneServer();
        var data = RandomBytes(400_000, 7);
        var asset = server.AddAsset("id/clean", "IMG_1000.HEIC", data);
        using var client = await ConnectAsync(server);
        var assets = await client.GetAllAssetsAsync().ConfigureAwait(false);
        var dir = NewTempDir();
        var logs = new List<string>();
        var stages = new List<TransferStage>();
        var service = new TransferService(client, dir, new TransferOptions { Level = AnalysisLevel.Normal }, logs.Add);
        var progress = new SyncProgress(p => stages.Add(p.Stage));

        var result = await service.TransferAsync(assets.Items[0], progress, CancellationToken.None).ConfigureAwait(false);

        Assert(result.Stage == TransferStage.Completed, $"Estado inesperado: {result.Stage} ({result.Error})");
        Assert(result.Attempts == 1 && result.Resumes == 0 && !result.Retried, "No debería haber reintentos");
        Assert(result.FinalPath is not null && File.Exists(result.FinalPath), "No existe el archivo final");
        Assert(File.ReadAllBytes(result.FinalPath!).SequenceEqual(data), "El contenido no coincide");
        Assert(result.Report is not null && result.Report.Passed && result.Report.Health == 100, "Informe de análisis inesperado");
        Assert(asset.AnalyzeCalls == 1 && asset.PrepareCalls == 1, $"Llamadas inesperadas: prepare={asset.PrepareCalls} analyze={asset.AnalyzeCalls}");
        Assert(!Directory.GetFiles(dir, "*.part").Any(), "Quedó un archivo .part");
        Assert(stages.Contains(TransferStage.Analyzing) && stages.Contains(TransferStage.Downloading) && stages.Contains(TransferStage.Verifying) && stages.Contains(TransferStage.Completed), "Faltan etapas de progreso: " + string.Join(",", stages));
        Assert(result.Bytes == data.Length, "Bytes transferidos incorrectos");

        // Segunda vez con el mismo nombre → « (1)».
        var again = await service.TransferAsync(assets.Items[0], null, CancellationToken.None).ConfigureAwait(false);
        Assert(again.Stage == TransferStage.Completed && again.FinalPath!.EndsWith("IMG_1000 (1).HEIC", StringComparison.Ordinal), $"Nombre duplicado incorrecto: {again.FinalPath}");
    }

    private static async Task TestDamagedSkipped()
    {
        using var server = new MockPhoneServer();
        server.AddAsset("id/bad", "VID_2000.MOV", RandomBytes(150_000, 11), isVideo: true, fault: MockPhoneServer.FaultMode.Damaged);
        using var client = await ConnectAsync(server);
        var assets = await client.GetAllAssetsAsync().ConfigureAwait(false);
        var dir = NewTempDir();
        var service = new TransferService(client, dir, new TransferOptions { Level = AnalysisLevel.Strict, AnalyzeBeforeTransfer = true, SkipDamaged = true });

        var result = await service.TransferAsync(assets.Items[0], null, CancellationToken.None).ConfigureAwait(false);

        Assert(result.Stage == TransferStage.SkippedDamaged, $"Estado inesperado: {result.Stage}");
        Assert(result.Report is not null && !result.Report.Passed && result.Report.ErrorCount == 1, "El informe debería tener 1 error");
        Assert(Directory.GetFiles(dir).Length == 0, "No debería haberse descargado nada");
        Assert(server.Assets[0].DownloadCalls == 0, "No debería haberse llamado a /download");
    }

    private static async Task TestDamagedNotSkipped()
    {
        using var server = new MockPhoneServer();
        server.AddAsset("id/bad2", "VID_2001.MOV", RandomBytes(90_000, 12), isVideo: true, fault: MockPhoneServer.FaultMode.Damaged);
        using var client = await ConnectAsync(server);
        var assets = await client.GetAllAssetsAsync().ConfigureAwait(false);
        var dir = NewTempDir();
        var service = new TransferService(client, dir, new TransferOptions { Level = AnalysisLevel.Light, SkipDamaged = false });

        var result = await service.TransferAsync(assets.Items[0], null, CancellationToken.None).ConfigureAwait(false);

        Assert(result.Stage == TransferStage.Completed, $"Estado inesperado: {result.Stage} ({result.Error})");
        Assert(result.Report is not null && !result.Report.Passed, "El informe debería conservarse con el error");
        Assert(File.Exists(result.FinalPath), "El archivo dañado debía transferirse igualmente");
    }

    private static async Task TestCorruptRetry()
    {
        using var server = new MockPhoneServer();
        var data = RandomBytes(250_000, 21);
        server.AddAsset("id/corrupt", "IMG_3000.HEIC", data, fault: MockPhoneServer.FaultMode.CorruptOnce);
        using var client = await ConnectAsync(server);
        var assets = await client.GetAllAssetsAsync().ConfigureAwait(false);
        var dir = NewTempDir();
        var logs = new List<string>();
        var service = new TransferService(client, dir, new TransferOptions { Level = AnalysisLevel.Light }, logs.Add);

        var result = await service.TransferAsync(assets.Items[0], null, CancellationToken.None).ConfigureAwait(false);

        Assert(result.Stage == TransferStage.Completed, $"Estado inesperado: {result.Stage} ({result.Error})");
        Assert(result.Attempts == 2, $"Se esperaban 2 intentos y hubo {result.Attempts}");
        Assert(result.Retried, "Debió marcar que hubo reintento");
        Assert(File.ReadAllBytes(result.FinalPath!).SequenceEqual(data), "El archivo final no es el correcto");
        Assert(server.Assets[0].FullDownloadCalls == 2, $"Descargas completas esperadas: 2, hubo {server.Assets[0].FullDownloadCalls}");
        Assert(logs.Any(l => l.Contains("verificación falló")), "Falta el registro de fallo de verificación");
        Assert(!Directory.GetFiles(dir, "*.part").Any(), "Quedó un archivo .part");
    }

    private static async Task TestResumeAfterCut()
    {
        using var server = new MockPhoneServer();
        var data = RandomBytes(600_000, 31);
        server.AddAsset("id/cut", "VID_4000.MOV", data, isVideo: true, fault: MockPhoneServer.FaultMode.TruncateOnce);
        using var client = await ConnectAsync(server);
        var assets = await client.GetAllAssetsAsync().ConfigureAwait(false);
        var dir = NewTempDir();
        var service = new TransferService(client, dir, new TransferOptions { Level = AnalysisLevel.Light }, _ => { });

        var result = await service.TransferAsync(assets.Items[0], null, CancellationToken.None).ConfigureAwait(false);

        Assert(result.Stage == TransferStage.Completed, $"Estado inesperado: {result.Stage} ({result.Error})");
        Assert(result.Resumes >= 1, $"Debería haberse reanudado al menos una vez (resumes={result.Resumes})");
        Assert(result.Attempts == 1, $"No debería haber consumido un intento completo (attempts={result.Attempts})");
        Assert(File.ReadAllBytes(result.FinalPath!).SequenceEqual(data), "El contenido final no coincide");
        Assert(server.Assets[0].FullDownloadCalls == 1 && server.Assets[0].DownloadCalls == 2, $"Llamadas inesperadas: full={server.Assets[0].FullDownloadCalls} total={server.Assets[0].DownloadCalls}");
    }

    private static async Task TestDuplicateName()
    {
        using var server = new MockPhoneServer();
        var data = RandomBytes(10_000, 41);
        server.AddAsset("id/dup", "IMG_5000.JPG", data);
        using var client = await ConnectAsync(server);
        var assets = await client.GetAllAssetsAsync().ConfigureAwait(false);
        var dir = NewTempDir();
        File.WriteAllBytes(Path.Combine(dir, "IMG_5000.JPG"), new byte[] { 1, 2, 3 });
        var service = new TransferService(client, dir, new TransferOptions { AnalyzeBeforeTransfer = false });

        var result = await service.TransferAsync(assets.Items[0], null, CancellationToken.None).ConfigureAwait(false);
        Assert(result.Stage == TransferStage.Completed, $"Estado inesperado: {result.Stage} ({result.Error})");
        Assert(result.FinalPath == Path.Combine(dir, "IMG_5000 (1).JPG"), $"Ruta inesperada: {result.FinalPath}");
        Assert(File.ReadAllBytes(Path.Combine(dir, "IMG_5000.JPG")).SequenceEqual(new byte[] { 1, 2, 3 }), "Se sobrescribió el archivo existente");
    }

    private static async Task TestNotFound()
    {
        using var server = new MockPhoneServer();
        using var client = await ConnectAsync(server);
        var dir = NewTempDir();
        var service = new TransferService(client, dir, new TransferOptions { AnalyzeBeforeTransfer = false });
        var asset = new AssetSummary { Id = "no/existe", Name = "fantasma.jpg", Kind = "photo" };
        var result = await service.TransferAsync(asset, null, CancellationToken.None).ConfigureAwait(false);
        Assert(result.Stage == TransferStage.Failed, $"Estado inesperado: {result.Stage}");
        Assert(result.Error is not null && result.Error.Contains("ya no existe"), $"Mensaje inesperado: {result.Error}");
    }

    private static async Task TestNoAnalysis()
    {
        using var server = new MockPhoneServer();
        server.AddAsset("id/noan", "IMG_6000.HEIC", RandomBytes(50_000, 51));
        using var client = await ConnectAsync(server);
        var assets = await client.GetAllAssetsAsync().ConfigureAwait(false);
        var dir = NewTempDir();
        var service = new TransferService(client, dir, new TransferOptions { AnalyzeBeforeTransfer = false, DeleteRemoteCacheAfter = false });
        var result = await service.TransferAsync(assets.Items[0], null, CancellationToken.None).ConfigureAwait(false);
        Assert(result.Stage == TransferStage.Completed, $"Estado inesperado: {result.Stage} ({result.Error})");
        Assert(result.Report is null, "No debería haber informe de análisis");
        Assert(server.Assets[0].AnalyzeCalls == 0, "No debería haberse llamado a /analyze");
    }

    /// <summary>IProgress&lt;T&gt; síncrono para pruebas.</summary>
    private sealed class SyncProgress : IProgress<TransferProgress>
    {
        private readonly Action<TransferProgress> _handler;
        public SyncProgress(Action<TransferProgress> handler) => _handler = handler;
        public void Report(TransferProgress value) => _handler(value);
    }
}
