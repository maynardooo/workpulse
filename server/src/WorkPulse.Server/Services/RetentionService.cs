using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WorkPulse.Server.Storage;

namespace WorkPulse.Server.Services;

/// <summary>
/// Opsi retensi (90 hari).
/// </summary>
public sealed record RetentionOptions(int RetentionDays = RetentionService.DefaultRetentionDays, bool Enabled = true);

/// <summary>Hasil satu sweep retensi.</summary>
public sealed record RetentionSweepResult(
    int SqliteRowsDeleted,
    int JsonlFilesDeleted,
    int JsonlFilesRewritten,
    int JsonlLinesDeleted,
    int JsonlLinesKeptUnparseable);

/// <summary>
/// Sweep retensi otomatis (M-O4, Fase 1.4): hapus data aktivitas lebih tua
/// dari RetentionDays — dari JSONL (sumber kebenaran) DAN SQLite
/// (read-model). Sekali saat startup, lalu berkala tiap 24 jam.
/// Hanya activity_lines / berkas activity_*.jsonl yang disentuh:
/// tokens.json, client_last_seen, live_config, app_rules, alias, versi
/// agent, dan discovered_clients TIDAK pernah dihapus retensi.
/// Satu sweep yang gagal dicatat (Warning) dan tidak menghentikan service
/// maupun server — sweep berikutnya mencoba lagi.
/// </summary>
public sealed class RetentionService : BackgroundService
{
    /// <summary>Retensi default 90 hari.</summary>
    public const int DefaultRetentionDays = 90;

    /// <summary>Jeda antar sweep berkala.</summary>
    public static readonly TimeSpan SweepInterval = TimeSpan.FromHours(24);

    private readonly SqliteStorage _sqlite;
    private readonly JsonlStorage _jsonl;
    private readonly RetentionOptions _options;
    private readonly ILogger<RetentionService> _logger;

    public RetentionService(
        SqliteStorage sqlite,
        JsonlStorage jsonl,
        ILogger<RetentionService> logger,
        RetentionOptions? options = null)
    {
        _sqlite = sqlite ?? throw new ArgumentNullException(nameof(sqlite));
        _jsonl = jsonl ?? throw new ArgumentNullException(nameof(jsonl));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options = options ?? new RetentionOptions();
        if (_options.RetentionDays < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "RetentionDays harus >= 1 (cutoff 0 hari akan menghapus data hari ini).");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("Retensi nonaktif (WORKPULSE_RETENTION_ENABLED=false).");
            return;
        }

        _logger.LogInformation("Retensi aktif: data aktivitas lebih tua dari {RetentionDays} hari dihapus, sweep tiap 24 jam.", _options.RetentionDays);

        // Sweep pertama langsung saat start (setelah rebuild startup di
        // Program.cs), lalu berkala. Loop berhenti saat host shutdown.
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var result = await SweepAsync(DateTimeOffset.UtcNow, stoppingToken).ConfigureAwait(false);
                _logger.LogInformation(
                    "Retensi: sweep selesai — SQLite {SqliteRowsDeleted} baris dihapus, JSONL {JsonlFilesDeleted} berkas dihapus, {JsonlFilesRewritten} berkas ditulis ulang, {JsonlLinesDeleted} baris dihapus ({JsonlLinesKeptUnparseable} baris gagal diparsing dipertahankan).",
                    result.SqliteRowsDeleted,
                    result.JsonlFilesDeleted,
                    result.JsonlFilesRewritten,
                    result.JsonlLinesDeleted,
                    result.JsonlLinesKeptUnparseable);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Retensi: sweep gagal; dicoba lagi pada jadwal berikutnya.");
            }

            try
            {
                await Task.Delay(SweepInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Satu sweep retensi pada `now` (cutoff = now - RetentionDays).
    /// `now` di-inject supaya tes deterministik (tanpa bergantung jam dinding).
    /// Urutan: JSONL dulu, baru SQLite. Bila proses mati di tengah sweep,
    /// SQLite masih berisi baris lama tapi JSONL sudah bersih — rebuild
    /// startup TIDAK menghidupkan data lama, dan sweep berikutnya
    /// membersihkan sisa SQLite. Urutan sebaliknya (SQLite dulu) akan
    /// membuat rebuild menghidupkan lagi data lama bila JSONL belum
    /// sempat di-prune.
    /// </summary>
    public async Task<RetentionSweepResult> SweepAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var cutoff = now.AddDays(-_options.RetentionDays);
        var jsonl = await _jsonl.PruneOlderThanAsync(cutoff, cancellationToken).ConfigureAwait(false);
        var sqliteRows = _sqlite.DeleteActivityOlderThan(cutoff);
        return new RetentionSweepResult(sqliteRows, jsonl.FilesDeleted, jsonl.FilesRewritten, jsonl.LinesDeleted, jsonl.LinesKeptUnparseable);
    }
}
