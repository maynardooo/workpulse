using System.Text.Json;
using System.Text.Json.Serialization;
using MonitoringKantor.Core.Domain;

namespace MonitoringKantor.Core.Storage;

public static class DailyReportSerializer
{
    private static readonly JsonSerializerOptions Options = CreateOptions();

    public static string Serialize(DailyActivityReport report)
    {
        DailyReportValidator.ValidateAndThrow(report);
        return JsonSerializer.Serialize(report, Options);
    }

    public static string SerializeSnapshot(MonitoringSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return JsonSerializer.Serialize(snapshot, Options);
    }

    public static DailyActivityReport Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) throw new ArgumentException("JSON laporan tidak boleh kosong.", nameof(json));
        DailyActivityReport report;
        try
        {
            report = JsonSerializer.Deserialize<DailyActivityReport>(json, Options)
                ?? throw new InvalidDataException("JSON laporan menghasilkan null.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("JSON laporan tidak dapat dideserialisasi sebagai JSON v1.", ex);
        }
        DailyReportValidator.ValidateAndThrow(report);
        return report;
    }

    private static JsonSerializerOptions CreateOptions() => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
    };
}
