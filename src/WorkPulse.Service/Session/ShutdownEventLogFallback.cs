using System.Diagnostics.Eventing.Reader;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using WorkPulse.Core.Domain;
using WorkPulse.Core.Storage;

namespace WorkPulse.Service.Session;

/// <summary>
/// Fallback rekonsiliasi marker shutdown yang hilang dari Windows Event Log.
/// Dipanggil saat Service start berikutnya untuk memastikan marker shutdown
/// tertulis di JSONL meskipun handler shutdown real-time gagal.
///
/// Catatan: Fast Startup (hybrid hibernate, default Windows 10/11) membuat
/// shutdown sering tidak menulis Event ID 6006. Fallback ini hanya rekonsiliasi,
/// bukan pengganti handler shutdown real-time.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ShutdownEventLogFallback : IDisposable
{
    private readonly IJsonLStateWriter _writer;
    private readonly ILogger<ShutdownEventLogFallback> _logger;
    private readonly Func<DateTimeOffset, DateTimeOffset?> _findLastShutdownEventTime;
    private bool _disposed;

    public ShutdownEventLogFallback(IJsonLStateWriter writer, ILogger<ShutdownEventLogFallback> logger)
        : this(writer, logger, null)
    {
    }

    // Seam untuk tes: sumber event dapat diganti agar tes tidak membaca
    // Event Log asli mesin yang menjalankan tes (hasilnya bergantung isi
    // log runner CI, bukan kode). Produksi selalu memakai jalur Event Log.
    internal ShutdownEventLogFallback(
        IJsonLStateWriter writer,
        ILogger<ShutdownEventLogFallback> logger,
        Func<DateTimeOffset, DateTimeOffset?>? findLastShutdownEventTime)
    {
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _findLastShutdownEventTime = findLastShutdownEventTime ?? FindLastShutdownEventTime;
    }

    /// <summary>
    /// Cek Event Log untuk shutdown yang markernya hilang dan tulis recovery marker.
    /// Idempotent: tidak menulis duplikat jika marker shutdown sudah ada di JSONL.
    /// </summary>
    public async Task ReconcileMissingShutdownMarkerAsync(
        DateTimeOffset lastJsonlWriteTime,
        CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ShutdownEventLogFallback));

        try
        {
            // Cari event shutdown di Windows Event Log setelah terakhir kali JSONL ditulis
            var shutdownTime = _findLastShutdownEventTime(lastJsonlWriteTime);
            if (shutdownTime is null) return;

            // Tulis marker shutdown dengan label recovered
            var shutdownTransition = StateTransition.Create(
                shutdownTime.Value, shutdownTime.Value,
                ComputerState.Shutdown, "SYSTEM", "System Shutdown (recovered: Event Log)");

            await _writer.WriteTransitionsAsync(new[] { shutdownTransition }, cancellationToken)
                .ConfigureAwait(false);

            _logger.LogInformation(
                "ShutdownEventLogFallback: marker shutdown recovered dari Event Log pada {Time:O}",
                shutdownTime.Value);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ShutdownEventLogFallback: gagal mencari/mengganti marker shutdown dari Event Log");
        }
    }

    /// <summary>
    /// Susun query XPath Event Log untuk event shutdown setelah
    /// <paramref name="afterTime"/>.
    /// TimeCreated/@SystemTime adalah UTC, jadi ambang batas harus diformat
    /// sebagai jam UTC (sufiks 'Z'), bukan jam lokal.
    /// </summary>
    internal static string BuildShutdownQuery(DateTimeOffset afterTime)
    {
        // Event ID shutdown: 1074 (User32), 6006 (EventLog clean stop),
        // 6008 (unexpected), 41 (Kernel-Power)
        var eventIds = new[] { 1074, 6006, 6008, 41 };
        var eventIdFilter = string.Join(" or ", eventIds.Select(id => $"[System[(EventID={id})]]"));

        // TimeCreated/@SystemTime adalah UTC: format sebagai jam UTC.
        // Format lama memakai jam lokal dengan literal 'Z' (7 jam telat di WIB).
        var afterTimeUtc = afterTime.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

        return $@"
                <QueryList>
                  <Query Id=""0"" Path=""System"">
                    <Select Path=""System"">
                      *[{eventIdFilter}] and
                      [System[TimeCreated[@SystemTime &gt;= '{afterTimeUtc}']]]
                    </Select>
                  </Query>
                </QueryList>";
    }

    private DateTimeOffset? FindLastShutdownEventTime(DateTimeOffset afterTime)
    {
        // Dulu: direktif prakondisi WINDOWS. Simbol WINDOWS hanya didefinisikan bila build
        // berjalan di Windows_NT, jadi build silang di viculus (Linux)
        // mengkompilasi cabang #else dan fallback selalu return null di DLL
        // hasil deploy (jebakan yang sama dengan bug pipe 3b18c0e).
        // Sekarang: pengecekan runtime, pola yang sama dengan
        // AgentPipeServer.CreatePipeWithAcl.
        if (!OperatingSystem.IsWindows())
        {
            _logger.LogDebug("ShutdownEventLogFallback: Event Log tidak tersedia pada platform non-Windows");
            return null;
        }

        try
        {
            var xpath = BuildShutdownQuery(afterTime);

            using var reader = new EventLogReader(xpath);
            EventRecord? lastRecord = null;
            while (true)
            {
                var record = reader.ReadEvent();
                if (record == null) break;
                lastRecord = record;
            }

            if (lastRecord is null || lastRecord.TimeCreated is null) return null;
            return lastRecord.TimeCreated.Value;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ShutdownEventLogFallback: tidak bisa membaca Event Log");
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
    }
}
