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
    private bool _disposed;

    public ShutdownEventLogFallback(IJsonLStateWriter writer, ILogger<ShutdownEventLogFallback> logger)
    {
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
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
            var shutdownTime = FindLastShutdownEventTime(lastJsonlWriteTime);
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

    private DateTimeOffset? FindLastShutdownEventTime(DateTimeOffset afterTime)
    {
#if WINDOWS
        try
        {
            // Event ID shutdown: 1074 (User32), 6006 (EventLog clean stop),
            // 6008 (unexpected), 41 (Kernel-Power)
            var eventIds = new[] { 1074, 6006, 6008, 41 };
            var eventIdFilter = string.Join(" or ", eventIds.Select(id => $"[System[(EventID={id})]]"));

            var xpath = $@"
                <QueryList>
                  <Query Id=""0"" Path=""System"">
                    <Select Path=""System"">
                      *[{eventIdFilter}] and
                      [System[TimeCreated[@SystemTime &gt;= '{afterTime:yyyy-MM-ddTHH:mm:ss.fffZ}']]]
                    </Select>
                  </Query>
                </QueryList>";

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
#else
        // Event Log hanya tersedia di Windows; pada platform lain, skip fallback
        _logger.LogDebug("ShutdownEventLogFallback: Event Log tidak tersedia pada platform non-Windows");
        return null;
#endif
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
    }
}