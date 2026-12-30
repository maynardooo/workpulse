using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using WorkPulse.Service.Session;
using Xunit;

namespace WorkPulse.Service.Tests;

#pragma warning disable CA1416 // ShutdownEventLogFallback is Windows-only; test ini hanya memakai jalur yang platform-agnostic (query builder + guard runtime).

/// <summary>
/// Perbaikan 2 (audit 2026-12-25, temuan Tinggi):
/// (a) direktif prakondisi WINDOWS membuat fallback mati di build silang viculus — sekarang
///     pengecekan runtime (pola AgentPipeServer.CreatePipeWithAcl);
/// (c) ambang batas XPath diformat sebagai jam lokal dengan sufiks 'Z'
///     (7 jam telat di WIB) — sekarang jam UTC.
/// </summary>
public sealed class ShutdownEventLogFallbackTests
{
    /// <summary>
    /// 10:00 WIB (+07:00) = 03:00 UTC. Query harus memakai jam UTC.
    /// </summary>
    [Fact]
    public void BuildShutdownQuery_UsesUtcHour_NotLocalHour()
    {
        var afterTime = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.FromHours(7));

        var query = ShutdownEventLogFallback.BuildShutdownQuery(afterTime);

        Assert.Contains("2026-12-25T03:00:00.000Z", query);
        Assert.DoesNotContain("10:00:00", query);
    }

    [Fact]
    public void BuildShutdownQuery_ContainsAllShutdownEventIds()
    {
        var query = ShutdownEventLogFallback.BuildShutdownQuery(
            new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero));

        Assert.Contains("[System[(EventID=1074)]]", query);
        Assert.Contains("[System[(EventID=6006)]]", query);
        Assert.Contains("[System[(EventID=6008)]]", query);
        Assert.Contains("[System[(EventID=41)]]", query);
    }

    /// <summary>
    /// Guard runtime: di Linux, reconcile tidak menulis apa-apa dan tidak throw
    /// (jalur Event Log dilewati, bukan crash).
    /// </summary>
    [Fact]
    public async Task Reconcile_OnLinux_WritesNothing_AndDoesNotThrow()
    {
        var writer = new MockJsonLStateWriter();
        var fallback = new ShutdownEventLogFallback(writer, NullLogger<ShutdownEventLogFallback>.Instance);

        await fallback.ReconcileMissingShutdownMarkerAsync(
            new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.FromHours(7)));

        Assert.Empty(writer.Transitions);
    }
}

#pragma warning restore CA1416
