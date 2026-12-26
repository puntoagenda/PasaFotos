using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using PasaFotos.Core;

namespace PasaFotosPC;

/// <summary>Fila de la lista de fotos/videos con su estado de transferencia.</summary>
public sealed class AssetItem : INotifyPropertyChanged
{
    private static readonly Brush Gray = Freeze(new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80)));
    private static readonly Brush Blue = Freeze(new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB)));
    private static readonly Brush Green = Freeze(new SolidColorBrush(Color.FromRgb(0x16, 0xA3, 0x4A)));
    private static readonly Brush Amber = Freeze(new SolidColorBrush(Color.FromRgb(0xB4, 0x53, 0x09)));
    private static readonly Brush Red = Freeze(new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26)));

    private bool _selected = true;
    private string _statusText = "En cola";
    private double _progress;
    private Brush _statusBrush = Gray;

    public AssetItem(AssetSummary summary)
    {
        Summary = summary;
    }

    public AssetSummary Summary { get; }
    public string Id => Summary.Id;
    public string Name => Summary.Name;
    public bool IsVideo => Summary.IsVideo;
    public string KindLabel => IsVideo ? "Video" : "Foto";
    public string MetaText { get; set; } = "";

    public bool Selected
    {
        get => _selected;
        set
        {
            if (_selected != value)
            {
                _selected = value;
                OnPropertyChanged();
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (_statusText != value)
            {
                _statusText = value;
                OnPropertyChanged();
            }
        }
    }

    public double Progress
    {
        get => _progress;
        private set
        {
            if (Math.Abs(_progress - value) > 0.01)
            {
                _progress = value;
                OnPropertyChanged();
            }
        }
    }

    public Brush StatusBrush
    {
        get => _statusBrush;
        private set
        {
            if (!ReferenceEquals(_statusBrush, value))
            {
                _statusBrush = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>Un resultado final impide reintentar la fila con «Transferir».</summary>
    public TransferStage? Stage { get; private set; }
    public TransferResult? Result { get; private set; }

    public event EventHandler? SelectionChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsPending => Stage is null or TransferStage.Failed or TransferStage.Canceled;

    public void ResetForTransfer()
    {
        Stage = null;
        Result = null;
        Progress = 0;
        StatusBrush = Gray;
        StatusText = "En cola";
    }

    public void ApplyProgress(TransferProgress p)
    {
        switch (p.Stage)
        {
            case TransferStage.Preparing:
                StatusText = "Preparando en el iPhone…";
                StatusBrush = Blue;
                Progress = 5;
                break;
            case TransferStage.Analyzing:
                StatusText = "Analizando…";
                StatusBrush = Blue;
                Progress = 10;
                break;
            case TransferStage.Downloading:
                StatusText = $"Descargando… {p.Fraction * 100:0}%";
                StatusBrush = Blue;
                Progress = 10 + p.Fraction * 80;
                break;
            case TransferStage.Verifying:
                StatusText = "Verificando integridad…";
                StatusBrush = Blue;
                Progress = 95;
                break;
            case TransferStage.SkippedDamaged:
                StatusText = "Omitido: dañado";
                StatusBrush = Amber;
                Progress = 0;
                break;
            case TransferStage.Failed:
                StatusText = "Error";
                StatusBrush = Red;
                break;
            case TransferStage.Canceled:
                StatusText = "Cancelado";
                StatusBrush = Gray;
                break;
        }
    }

    public void ApplyResult(TransferResult result)
    {
        Result = result;
        Stage = result.Stage;
        switch (result.Stage)
        {
            case TransferStage.Completed:
                Progress = 100;
                StatusBrush = Green;
                var extra = result.Retried ? ", con reintentos" : "";
                StatusText = $"Completado ({Format.Bytes(result.Bytes)}{extra})";
                break;
            case TransferStage.SkippedDamaged:
                Progress = 0;
                StatusBrush = Amber;
                StatusText = "Omitido: dañado";
                break;
            case TransferStage.Canceled:
                StatusBrush = Gray;
                StatusText = "Cancelado";
                break;
            default:
                StatusBrush = Red;
                StatusText = "Error: " + (result.Error ?? "desconocido");
                break;
        }
    }

    private static Brush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
