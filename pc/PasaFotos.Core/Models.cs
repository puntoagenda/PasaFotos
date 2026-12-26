using System.Text.Json;
using System.Text.Json.Serialization;

namespace PasaFotos.Core;

public static class Protocol
{
    public const int Version = 1;
    public const string AppName = "PasaFotos";
    public const int DefaultPort = 8765;
    /// <summary>La app iOS prueba los puertos 8765..8776 antes de rendirse.</summary>
    public const int PortAttempts = 12;
    public const string BonjourService = "_pasafotos._tcp";

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

public sealed record PhoneInfo
{
    public string App { get; init; } = "";
    public string Version { get; init; } = "";
    public int Proto { get; init; }
    public string Device { get; init; } = "";
    public string Name { get; init; } = "";
    public int Port { get; init; }
    public string Background { get; init; } = "";
}

public sealed record AssetSummary
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Kind { get; init; } = "photo";
    public string? CreatedAt { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public double? Duration { get; init; }
    public bool Edited { get; init; }
    public bool Favorite { get; init; }
    public long? Size { get; init; }

    [JsonIgnore]
    public bool IsVideo => string.Equals(Kind, "video", StringComparison.OrdinalIgnoreCase);
}

public sealed record AssetListResponse
{
    public int Total { get; init; }
    public int Offset { get; init; }
    public int Count { get; init; }
    public List<AssetSummary> Items { get; init; } = new();
}

public sealed record PrepareResponse
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Kind { get; init; } = "photo";
    public long Size { get; init; }
    public string Sha256 { get; init; } = "";
    public bool Edited { get; init; }
}

public sealed record AnalysisIssue
{
    public string Severity { get; init; } = "info";
    public string Code { get; init; } = "";
    public string Message { get; init; } = "";
}

public sealed record AnalysisReport
{
    public string Id { get; init; } = "";
    public string Level { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Sha256 { get; init; } = "";
    public long Size { get; init; }
    public bool Passed { get; init; }
    public int Health { get; init; }
    public List<AnalysisIssue> Issues { get; init; } = new();
    public Dictionary<string, double> Metrics { get; init; } = new();

    [JsonIgnore]
    public int ErrorCount => Issues.Count(i => i.Severity == "error");

    [JsonIgnore]
    public int WarningCount => Issues.Count(i => i.Severity == "warning");
}

public enum AnalysisLevel
{
    Light,
    Normal,
    Strict,
}

public static class AnalysisLevelExtensions
{
    public static string ToWire(this AnalysisLevel level) => level switch
    {
        AnalysisLevel.Light => "light",
        AnalysisLevel.Normal => "normal",
        AnalysisLevel.Strict => "strict",
        _ => "normal",
    };

    public static string ToSpanish(this AnalysisLevel level) => level switch
    {
        AnalysisLevel.Light => "Ligero",
        AnalysisLevel.Normal => "Normal",
        AnalysisLevel.Strict => "Estricto",
        _ => "Normal",
    };

    public static AnalysisLevel ParseWire(string value) => value.Trim().ToLowerInvariant() switch
    {
        "light" => AnalysisLevel.Light,
        "strict" => AnalysisLevel.Strict,
        _ => AnalysisLevel.Normal,
    };
}

public sealed record ErrorResponse
{
    public string Error { get; init; } = "";
}

public sealed class PhoneException : Exception
{
    public int StatusCode { get; }

    public PhoneException(string message, int statusCode = 0) : base(message)
    {
        StatusCode = statusCode;
    }
}

/// <summary>Error de red/HTTP que merece reintento (frente a un 4xx definitivo).</summary>
public sealed class TransientPhoneException : Exception
{
    public TransientPhoneException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}
