using WorkPulse.Server.Services;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes ServerTime: deteksi lokal, override dashboard, dan matematika tanggal.
/// Zona yang dipakai di tes adalah IANA (Linux/container); Windows memakai
/// nama yang sama lewat FindSystemTimeZoneById bila tersedia.
/// </summary>
public class ServerTimeTests
{
    private static string TempSettingsPath()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"workpulse-servertime-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "timezone.json");
    }

    [Fact]
    public void Default_NoOverride_UsesLocalZone()
    {
        var time = new ServerTime(null);
        Assert.False(time.IsOverridden);
        Assert.Equal(TimeZoneInfo.Local.Id, time.ZoneId);
        Assert.Same(TimeZoneInfo.Local, time.Zone);
    }

    [Fact]
    public void TrySetOverride_ValidZone_SetsEffectiveZone()
    {
        var time = new ServerTime(TempSettingsPath());
        Assert.True(time.TrySetOverride("Asia/Makassar", out var error));
        Assert.Null(error);
        Assert.True(time.IsOverridden);
        Assert.Equal("Asia/Makassar", time.ZoneId);
    }

    [Fact]
    public void TrySetOverride_UnknownZone_ReturnsFalse_KeepsZone()
    {
        var time = new ServerTime(TempSettingsPath());
        Assert.True(time.TrySetOverride("Asia/Makassar", out _));
        Assert.False(time.TrySetOverride("Zona/TidakAda", out var error));
        Assert.NotNull(error);
        Assert.Equal("Asia/Makassar", time.ZoneId);
        Assert.True(time.IsOverridden);
    }

    [Fact]
    public void TrySetOverride_Auto_ClearsOverride()
    {
        var time = new ServerTime(TempSettingsPath());
        Assert.True(time.TrySetOverride("Asia/Makassar", out _));
        Assert.True(time.TrySetOverride("auto", out var error));
        Assert.Null(error);
        Assert.False(time.IsOverridden);
        Assert.Equal(TimeZoneInfo.Local.Id, time.ZoneId);
    }

    [Fact]
    public void TrySetOverride_Null_ClearsOverride()
    {
        var time = new ServerTime(TempSettingsPath());
        Assert.True(time.TrySetOverride("Asia/Makassar", out _));
        Assert.True(time.TrySetOverride(null, out _));
        Assert.False(time.IsOverridden);
    }

    [Fact]
    public void Override_PersistsAcrossInstances()
    {
        var path = TempSettingsPath();
        var first = new ServerTime(path);
        Assert.True(first.TrySetOverride("Asia/Makassar", out _));

        var second = new ServerTime(path);
        Assert.True(second.IsOverridden);
        Assert.Equal("Asia/Makassar", second.ZoneId);
    }

    [Fact]
    public void Today_DiffersBetweenMakassarAndJakarta()
    {
        // 16:30 UTC = 00:30 WITA (30 Des) tapi 23:30 WIB (29 Des).
        var instant = new DateTimeOffset(2026, 12, 29, 16, 30, 0, TimeSpan.Zero);
        var makassar = new ServerTime(TempSettingsPath());
        Assert.True(makassar.TrySetOverride("Asia/Makassar", out _));
        var jakarta = new ServerTime(TempSettingsPath());
        Assert.True(jakarta.TrySetOverride("Asia/Jakarta", out _));

        Assert.Equal(new DateOnly(2026, 12, 30), makassar.Today(instant));
        Assert.Equal(new DateOnly(2026, 12, 29), jakarta.Today(instant));
        Assert.Equal(new DateOnly(2026, 12, 30), makassar.DateOf(instant));
    }

    [Fact]
    public void StartOfDay_EndOfDay_UseEffectiveZoneOffset()
    {
        var time = new ServerTime(TempSettingsPath());
        Assert.True(time.TrySetOverride("Asia/Makassar", out _));
        var date = new DateOnly(2026, 12, 30);

        var start = time.StartOfDay(date);
        Assert.Equal(TimeSpan.FromHours(8), start.Offset);
        Assert.Equal(new DateTimeOffset(2026, 12, 29, 16, 0, 0, TimeSpan.Zero), start);

        var end = time.EndOfDay(date);
        Assert.Equal(TimeSpan.FromHours(8), end.Offset);
        Assert.Equal(new DateOnly(2026, 12, 30), time.DateOf(end));
    }
}
