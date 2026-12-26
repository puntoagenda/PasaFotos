using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PasaFotos.Core;

namespace PasaFotosPC;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<AssetItem> _allAssets = new();
    private readonly ObservableCollection<AssetItem> _view = new();
    private readonly List<UsbConnection> _usbConnections = new();

    private PhoneClient? _client;
    private UsbConnection? _activeUsb;
    private CancellationTokenSource? _discoverCts;
    private CancellationTokenSource? _transferCts;
    private bool _busy;

    public MainWindow()
    {
        InitializeComponent();
        AssetsList.ItemsSource = _view;
        DestBox.Text = DefaultDestination();
        UpdateOptionsNote();
        UpdateCounts();
        StatusText.Text = "Listo. Conecta tu iPhone para empezar.";
    }

    private static string DefaultDestination()
    {
        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (string.IsNullOrEmpty(pictures))
        {
            pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }
        return Path.Combine(pictures, "PasaFotos");
    }

    // MARK: - Conexión

    private void DevicesCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ConnectBtn is not null)
        {
            ConnectBtn.IsEnabled = DevicesCombo.SelectedItem is not null && !_busy;
        }
    }

    private void AddDevice(FoundDevice device)
    {
        var existing = DevicesCombo.Items.OfType<FoundDevice>()
            .FirstOrDefault(d => d.BaseUri == device.BaseUri);
        if (existing is not null)
        {
            return;
        }
        DevicesCombo.Items.Add(device);
        if (DevicesCombo.SelectedIndex < 0)
        {
            DevicesCombo.SelectedIndex = 0;
        }
    }

    private async void Wifi_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }
        _discoverCts?.Cancel();
        _discoverCts?.Dispose();
        _discoverCts = new CancellationTokenSource();
        var ct = _discoverCts.Token;
        _busy = true;
        WifiBtn.IsEnabled = false;
        ConnStatus.Text = "Buscando iPhones en la red Wi-Fi…";
        var progress = new Progress<string>(message => ConnStatus.Text = message);
        try
        {
            var found = await Discovery.FindWifiAsync(
                progress,
                device => Dispatcher.Invoke(() => AddDevice(device)),
                ct);
            ConnStatus.Text = found.Count == 0
                ? "No se encontró ningún iPhone en la red local. Comprueba que el iPhone esté en la misma Wi-Fi y que PasaFotos esté abierta; también puedes usar el cable o escribir la dirección."
                : $"Se encontraron {found.Count} dispositivo(s). Elige uno en la lista y pulsa «Conectar».";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ConnStatus.Text = "Error en la búsqueda: " + ex.Message;
        }
        finally
        {
            _busy = false;
            WifiBtn.IsEnabled = true;
            ConnectBtn.IsEnabled = DevicesCombo.SelectedItem is not null;
        }
    }

    private async void Usb_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }
        _busy = true;
        UsbBtn.IsEnabled = false;
        ConnStatus.Text = "Buscando iPhones conectados por USB…";
        try
        {
            // Descartar conexiones USB antiguas que ya no se estén usando.
            foreach (var old in _usbConnections.Where(c => !ReferenceEquals(c, _activeUsb)).ToList())
            {
                _usbConnections.Remove(old);
                old.Dispose();
            }
            var result = await UsbBridge.FindUsbDevicesAsync();
            foreach (var connection in result.Connections)
            {
                _usbConnections.Add(connection);
                AddDevice(new FoundDevice(connection.Client.BaseUri, connection.Client.Info, "USB"));
            }
            if (result.Connections.Count == 0)
            {
                ConnStatus.Text = result.Note ?? "No se encontró ningún iPhone por USB.";
                if (result.Note is not null)
                {
                    AppendLog("USB: " + result.Note);
                }
            }
            else
            {
                ConnStatus.Text = $"Se encontraron {result.Connections.Count} iPhone(s) por USB. Elige uno en la lista y pulsa «Conectar».";
            }
        }
        catch (Exception ex)
        {
            ConnStatus.Text = "Error al buscar por USB: " + ex.Message;
        }
        finally
        {
            _busy = false;
            UsbBtn.IsEnabled = true;
            ConnectBtn.IsEnabled = DevicesCombo.SelectedItem is not null;
        }
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (DevicesCombo.SelectedItem is FoundDevice device)
        {
            await ConnectAsync(device.BaseUri, device.Source);
        }
    }

    private async void Manual_Click(object sender, RoutedEventArgs e)
    {
        await ConnectManualAsync();
    }

    private async void ManualBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await ConnectManualAsync();
        }
    }

    private async Task ConnectManualAsync()
    {
        if (!Discovery.TryParseManualAddress(ManualBox.Text, out var host, out var port))
        {
            ConnStatus.Text = "Dirección no válida. Ejemplos: 192.168.1.50:8765 o mi-iphone.local";
            return;
        }
        var uri = new UriBuilder("http", host, port).Uri;
        await ConnectAsync(uri, "Manual");
    }

    private PhoneClient? FindUsbClient(Uri baseUri) =>
        _usbConnections.FirstOrDefault(c => c.Client.BaseUri == baseUri)?.Client;

    private async Task ConnectAsync(Uri baseUri, string source)
    {
        if (_busy)
        {
            return;
        }
        _busy = true;
        ConnectBtn.IsEnabled = false;
        ManualBtn.IsEnabled = false;
        DevicesCombo.IsEnabled = false;
        ConnStatus.Text = "Conectando…";
        try
        {
            var usbClient = FindUsbClient(baseUri);
            // Si ya estamos conectados a ese mismo iPhone, solo recargamos la lista.
            if (_client is not null && _client.BaseUri == baseUri)
            {
                await LoadAssetsAsync();
                return;
            }

            var info = usbClient?.Info ?? await PhoneClient.TryFetchInfoAsync(baseUri);
            if (info is null)
            {
                ConnStatus.Text = "No hay respuesta de PasaFotos en esa dirección. Comprueba que la app esté abierta en el iPhone y que ambos estén en la misma red.";
                AppendLog($"Sin respuesta en {baseUri}");
                return;
            }

            DisconnectCurrent();
            _client = new PhoneClient(baseUri, info, source);
            _activeUsb = _usbConnections.FirstOrDefault(c => c.Client.BaseUri == baseUri);
            ConnStatus.Text = $"Conectado a {info.Name} ({info.Device}) por {source}. Cargando la fototeca…";
            AppendLog($"Conectado a {info.Name} · {info.Device} · {baseUri}");
            await LoadAssetsAsync();
        }
        catch (Exception ex)
        {
            ConnStatus.Text = "No se pudo conectar: " + ex.Message;
            AppendLog("Error al conectar: " + ex.Message);
        }
        finally
        {
            _busy = false;
            ManualBtn.IsEnabled = true;
            DevicesCombo.IsEnabled = true;
            ConnectBtn.IsEnabled = DevicesCombo.SelectedItem is not null;
        }
    }

    private void DisconnectCurrent()
    {
        _client?.Dispose();
        _client = null;
        if (_activeUsb is not null)
        {
            _usbConnections.Remove(_activeUsb);
            _activeUsb.Dispose();
            _activeUsb = null;
        }
        _allAssets.Clear();
        _view.Clear();
        RefreshBtn.IsEnabled = false;
        UpdateCounts();
    }

    // MARK: - Fototeca

    private async Task LoadAssetsAsync()
    {
        if (_client is null)
        {
            return;
        }
        var client = _client;
        StatusText.Text = "Cargando la lista de fotos y videos…";
        try
        {
            var all = await client.GetAllAssetsAsync();
            if (!ReferenceEquals(client, _client))
            {
                return; // se cambió de conexión mientras cargaba
            }
            _allAssets.Clear();
            foreach (var summary in all.Items)
            {
                var item = new AssetItem(summary)
                {
                    Selected = true,
                    MetaText = BuildMeta(summary),
                };
                item.SelectionChanged += OnItemSelectionChanged;
                _allAssets.Add(item);
            }
            ApplyFilter();
            RefreshBtn.IsEnabled = true;
            var videos = _allAssets.Count(a => a.IsVideo);
            StatusText.Text = $"{_allAssets.Count} archivo(s) en el iPhone · {videos} video(s) y {_allAssets.Count - videos} foto(s).";
            AppendLog($"Fototeca cargada: {_allAssets.Count} archivo(s).");
        }
        catch (Exception ex)
        {
            StatusText.Text = "No se pudo cargar la lista: " + ex.Message;
            AppendLog("Error al cargar la lista: " + ex.Message);
        }
    }

    private static string BuildMeta(AssetSummary s)
    {
        var parts = new List<string> { s.IsVideo ? "Video" : "Foto" };
        if (s.IsVideo && s.Duration is > 0)
        {
            parts.Add(Format.Duration(s.Duration));
        }
        if (s.Width > 0 && s.Height > 0)
        {
            parts.Add($"{s.Width}×{s.Height}");
        }
        var date = Format.Date(s.CreatedAt);
        if (date.Length > 0)
        {
            parts.Add(date);
        }
        if (s.Favorite)
        {
            parts.Add("★ favorito");
        }
        if (s.Edited)
        {
            parts.Add("editado");
        }
        return string.Join("  ·  ", parts);
    }

    private void OnItemSelectionChanged(object? sender, EventArgs e)
    {
        UpdateCounts();
    }

    private void ApplyFilter()
    {
        if (AssetsList is null || KindCombo is null)
        {
            return;
        }
        var kindIndex = KindCombo.SelectedIndex;
        var search = SearchBox?.Text?.Trim() ?? "";
        _view.Clear();
        foreach (var item in _allAssets)
        {
            if (kindIndex == 1 && item.IsVideo)
            {
                continue;
            }
            if (kindIndex == 2 && !item.IsVideo)
            {
                continue;
            }
            if (search.Length > 0 && item.Name.IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }
            _view.Add(item);
        }
        UpdateCounts();
    }

    private void UpdateCounts()
    {
        if (CountText is null || TransferBtn is null)
        {
            return;
        }
        var selected = _allAssets.Count(a => a.Selected);
        CountText.Text = $"{_view.Count} visibles · {selected} seleccionados";
        TransferBtn.IsEnabled = _client is not null && _transferCts is null && _view.Any(a => a.Selected && a.IsPending);
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        ApplyFilter();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ApplyFilter();
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _view)
        {
            item.Selected = true;
        }
    }

    private void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _view)
        {
            item.Selected = false;
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (_transferCts is not null)
        {
            return;
        }
        RefreshBtn.IsEnabled = false;
        await LoadAssetsAsync();
    }

    // MARK: - Opciones

    private AnalysisLevel CurrentLevel()
    {
        if (rbStrict?.IsChecked == true)
        {
            return AnalysisLevel.Strict;
        }
        if (rbLight?.IsChecked == true)
        {
            return AnalysisLevel.Light;
        }
        return AnalysisLevel.Normal;
    }

    private void Level_Checked(object sender, RoutedEventArgs e)
    {
        UpdateOptionsNote();
    }

    private void Options_Changed(object sender, RoutedEventArgs e)
    {
        UpdateOptionsNote();
    }

    private void UpdateOptionsNote()
    {
        if (LevelNote is null || AnalyzeCheck is null || SkipCheck is null)
        {
            return;
        }
        var analyze = AnalyzeCheck.IsChecked == true;
        SkipCheck.IsEnabled = analyze;
        if (!analyze)
        {
            LevelNote.Text = "No se analizará en el iPhone: solo se comprueba que el tamaño y el SHA-256 de lo descargado coincidan con los del archivo original.";
            return;
        }
        var level = CurrentLevel().ToSpanish();
        LevelNote.Text = SkipCheck.IsChecked == true
            ? $"Se analizará cada archivo en nivel {level} antes de descargarlo; los que tengan errores se omitirán y se anotarán en el registro. Tras descargar siempre se comprueba el SHA-256."
            : $"Se analizará cada archivo en nivel {level} antes de descargarlo, pero se descargará aunque tenga errores (se anotará en el registro). Tras descargar siempre se comprueba el SHA-256.";
    }

    private void ChooseDest_Click(object sender, RoutedEventArgs e)
    {
        var initial = Directory.Exists(DestBox.Text)
            ? DestBox.Text
            : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Elegir carpeta de destino",
            InitialDirectory = initial,
        };
        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            DestBox.Text = dialog.FolderName;
        }
    }

    // MARK: - Transferencia

    private void SetTransferUi(bool running)
    {
        TransferBtn.IsEnabled = false;
        CancelBtn.IsEnabled = running;
        RefreshBtn.IsEnabled = !running && _client is not null;
        DevicesCombo.IsEnabled = !running;
        ConnectBtn.IsEnabled = !running && DevicesCombo.SelectedItem is not null;
        WifiBtn.IsEnabled = !running;
        UsbBtn.IsEnabled = !running;
        ManualBtn.IsEnabled = !running;
        AnalyzeCheck.IsEnabled = !running;
        LevelPanel.IsEnabled = !running;
        SkipCheck.IsEnabled = !running && AnalyzeCheck.IsChecked == true;
        ChooseDestBtn.IsEnabled = !running;
    }

    private async void Transfer_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || _transferCts is not null)
        {
            return;
        }
        var items = _view.Where(a => a.Selected && a.IsPending).ToList();
        if (items.Count == 0)
        {
            StatusText.Text = "No hay archivos seleccionados pendientes de transferir.";
            return;
        }
        var destination = DestBox.Text.Trim();
        if (destination.Length == 0)
        {
            StatusText.Text = "Elige una carpeta de destino.";
            return;
        }
        try
        {
            Directory.CreateDirectory(destination);
        }
        catch (Exception ex)
        {
            StatusText.Text = "No se puede crear la carpeta de destino: " + ex.Message;
            return;
        }

        var options = new TransferOptions
        {
            Level = CurrentLevel(),
            AnalyzeBeforeTransfer = AnalyzeCheck.IsChecked == true,
            SkipDamaged = SkipCheck.IsChecked == true,
        };
        var service = new TransferService(_client, destination, options, AppendLog);

        var cts = new CancellationTokenSource();
        _transferCts = cts;
        SetTransferUi(true);
        foreach (var item in items)
        {
            item.ResetForTransfer();
        }

        AppendLog($"— Iniciando transferencia de {items.Count} archivo(s) a {destination}" +
                  (options.AnalyzeBeforeTransfer ? $" · análisis {options.Level.ToSpanish()}{(options.SkipDamaged ? " (omitir dañados)" : "")}" : " · sin análisis"));
        SummaryText.Text = "";
        var stopwatch = Stopwatch.StartNew();
        var completed = 0;
        var skipped = 0;
        var failed = 0;
        var canceled = 0;
        long totalBytes = 0;
        var problems = new List<string>();
        var index = 0;

        try
        {
            foreach (var item in items)
            {
                index++;
                if (cts.IsCancellationRequested)
                {
                    break;
                }
                var currentIndex = index;
                var currentItem = item;
                StatusText.Text = $"Transfiriendo {currentIndex} de {items.Count}: {currentItem.Name}";
                var progress = new Progress<TransferProgress>(p =>
                {
                    currentItem.ApplyProgress(p);
                    StatusText.Text = $"{currentIndex}/{items.Count} · {currentItem.Name} · {p.Message}";
                });

                TransferResult result;
                try
                {
                    result = await service.TransferAsync(currentItem.Summary, progress, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    result = new TransferResult { AssetId = currentItem.Id, AssetName = currentItem.Name, Stage = TransferStage.Canceled, Error = "Cancelado." };
                }
                catch (Exception ex)
                {
                    AppendLog($"✘ {currentItem.Name}: {ex.Message}");
                    result = new TransferResult { AssetId = currentItem.Id, AssetName = currentItem.Name, Stage = TransferStage.Failed, Error = ex.Message };
                }

                currentItem.ApplyResult(result);
                switch (result.Stage)
                {
                    case TransferStage.Completed:
                        completed++;
                        totalBytes += result.Bytes;
                        break;
                    case TransferStage.SkippedDamaged:
                        skipped++;
                        problems.Add($"{result.AssetName}: dañado (omitido).");
                        break;
                    case TransferStage.Canceled:
                        canceled++;
                        break;
                    default:
                        failed++;
                        problems.Add($"{result.AssetName}: {result.Error ?? "error desconocido"}.");
                        break;
                }
                UpdateSummary(completed, skipped, failed, canceled, items.Count, totalBytes, stopwatch.Elapsed, running: true);
            }
        }
        finally
        {
            _transferCts = null;
            cts.Dispose();
            SetTransferUi(false);
            UpdateCounts();
        }

        if (cts.IsCancellationRequested)
        {
            canceled = items.Count - completed - skipped - failed;
            foreach (var item in items.Where(a => a.IsPending && a.Stage is null))
            {
                item.ApplyProgress(new TransferProgress { Stage = TransferStage.Canceled });
            }
        }

        UpdateSummary(completed, skipped, failed, canceled, items.Count, totalBytes, stopwatch.Elapsed, running: false);
        foreach (var problem in problems)
        {
            AppendLog("  · " + problem);
        }
        AppendLog($"— Fin: {completed} completado(s), {skipped} omitido(s), {failed} con error, {canceled} cancelado(s) · {Format.Bytes(totalBytes)} en {stopwatch.Elapsed:mm\\:ss}.");
        StatusText.Text = failed == 0 && skipped == 0 && canceled == 0
            ? $"Listo: {completed} archivo(s) transferido(s) y verificado(s) en «{destination}»."
            : $"Terminado con incidencias: {completed} completado(s), {skipped} omitido(s), {failed} con error, {canceled} cancelado(s). Revisa el registro.";
    }

    private void UpdateSummary(int completed, int skipped, int failed, int canceled, int total, long bytes, TimeSpan elapsed, bool running)
    {
        var lines = new List<string>
        {
            running ? $"Progreso: {completed + skipped + failed + canceled} de {total}" : $"Resultado: {completed} de {total} transferido(s)",
            $"Completados: {completed}  ·  Omitidos por daños: {skipped}  ·  Con error: {failed}  ·  Cancelados: {canceled}",
            $"Transferido: {Format.Bytes(bytes)}  ·  Tiempo: {elapsed:mm\\:ss}",
        };
        SummaryText.Text = string.Join("\n", lines);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_transferCts is not null)
        {
            StatusText.Text = "Cancelando… (se termina la parte en curso)";
            CancelBtn.IsEnabled = false;
            _transferCts.Cancel();
        }
    }

    // MARK: - Utilidades

    private void AppendLog(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => AppendLog(message));
            return;
        }
        if (LogBox is null)
        {
            return;
        }
        LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        LogBox.ScrollToEnd();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        _transferCts?.Cancel();
        _discoverCts?.Cancel();
        DisconnectCurrent();
        foreach (var connection in _usbConnections.ToList())
        {
            connection.Dispose();
        }
        _usbConnections.Clear();
    }
}
