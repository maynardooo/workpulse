using System.Text.Json;

namespace WorkPulse.Server.Services;

/// <summary>
/// Waktu server: zona efektif = override (bila diatur dari dashboard)
/// atau zona lokal sistem. Menggantikan JakartaTime (hardcode Asia/Jakarta).
///
/// Override disimpan di <c>timezone.json</c> (dataRoot) dan dibaca saat start;
/// diubah lewat POST /admin/timezone tanpa restart. Bila tidak ada override,
/// zona lokal sistem yang dipakai — di container Docker ini UTC kecuali
/// container diberi zona waktu host (mount /etc/localtime atau TZ).
/// </summary>
public interface IServerTime
{
    /// <summary>Zona waktu efektif (override bila ada, kalau tidak zona lokal).</summary>
    TimeZoneInfo Zone { get; }

    /// <summary>Id zona efektif (mis. "Asia/Makassar", "Asia/Jakarta", "UTC").</summary>
    string ZoneId { get; }

    /// <summary>True bila zona efektif berasal dari override dashboard.</summary>
    bool IsOverridden { get; }

    /// <summary>Jam sekarang dalam zona efektif.</summary>
    DateTimeOffset Now { get; }

    /// <summary>Tanggal "hari ini" dalam zona efektif untuk satu instan UTC.</summary>
    DateOnly Today(DateTimeOffset utcNow);

    /// <summary>Tanggal kalender (zona efektif) dari satu instan.</summary>
    DateOnly DateOf(DateTimeOffset instant);

    /// <summary>Awal hari (00:00 zona efektif) dari satu tanggal.</summary>
    DateTimeOffset StartOfDay(DateOnly date);

    /// <summary>Akhir hari (23:59:59.9999999 zona efektif) dari satu tanggal.</summary>
    DateTimeOffset EndOfDay(DateOnly date);

    /// <summary>
    /// Atur override zona waktu. <paramref name="zoneId"/> null/kosong/"auto"
    /// menghapus override (kembali ke deteksi lokal). False + pesan bila
    /// zona tidak dikenal.
    /// </summary>
    bool TrySetOverride(string? zoneId, out string? error);
}

public sealed class ServerTime : IServerTime
{
    private readonly string? _settingsPath;
    private readonly ILogger<ServerTime>? _logger;
    private readonly object _gate = new();
    private string? _overrideZoneId;

    public ServerTime(string? settingsPath, ILogger<ServerTime>? logger = null)
    {
        _settingsPath = settingsPath;
        _logger = logger;
        _overrideZoneId = ReadOverrideFromDisk();
    }

    public TimeZoneInfo Zone => ResolveEffectiveZone();

    public string ZoneId => Zone.Id;

    public bool IsOverridden => _overrideZoneId is not null;

    public DateTimeOffset Now => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Zone);

    public DateOnly Today(DateTimeOffset utcNow)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utcNow, Zone).DateTime);

    public DateOnly DateOf(DateTimeOffset instant)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, Zone).DateTime);

    public DateTimeOffset StartOfDay(DateOnly date)
    {
        var dt = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return new DateTimeOffset(dt, Zone.GetUtcOffset(dt));
    }

    public DateTimeOffset EndOfDay(DateOnly date)
    {
        var dt = date.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Unspecified);
        return new DateTimeOffset(dt, Zone.GetUtcOffset(dt));
    }

    public bool TrySetOverride(string? zoneId, out string? error)
    {
        error = null;
        var normalized = string.IsNullOrWhiteSpace(zoneId) ? null : zoneId.Trim();
        if (normalized is not null
            && !string.Equals(normalized, "auto", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryResolveZone(normalized, out _))
            {
                error = $"Zona waktu tidak dikenal: {normalized}";
                return false;
            }
        }
        else
        {
            normalized = null;
        }

        lock (_gate)
        {
            _overrideZoneId = normalized;
            WriteOverrideToDisk(normalized);
        }

        _logger?.LogInformation(
            "Zona waktu server diubah ke {Zone} (override: {Overridden}).",
            ZoneId, IsOverridden);
        return true;
    }

    private TimeZoneInfo ResolveEffectiveZone()
    {
        string? overrideId;
        lock (_gate)
        {
            overrideId = _overrideZoneId;
        }

        if (overrideId is not null && TryResolveZone(overrideId, out var zone))
        {
            return zone;
        }

        return TimeZoneInfo.Local;
    }

    private static bool TryResolveZone(string id, out TimeZoneInfo zone)
    {
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(id);
            return true;
        }
        catch (TimeZoneNotFoundException)
        {
            zone = TimeZoneInfo.Utc;
            return false;
        }
        catch (InvalidTimeZoneException)
        {
            zone = TimeZoneInfo.Utc;
            return false;
        }
    }

    private string? ReadOverrideFromDisk()
    {
        if (_settingsPath is null || !File.Exists(_settingsPath))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(_settingsPath);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("zone_id", out var zoneId)
                && zoneId.ValueKind == JsonValueKind.String)
            {
                var id = zoneId.GetString();
                if (!string.IsNullOrWhiteSpace(id) && TryResolveZone(id, out _))
                {
                    return id;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "Gagal membaca override zona waktu dari {Path}; memakai zona lokal.", _settingsPath);
        }

        return null;
    }

    private void WriteOverrideToDisk(string? zoneId)
    {
        if (_settingsPath is null)
        {
            return;
        }

        try
        {
            var dir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(new { zone_id = zoneId });
            var tmp = _settingsPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _settingsPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "Gagal menyimpan override zona waktu ke {Path}; override hanya berlaku sampai restart.", _settingsPath);
        }
    }
}
