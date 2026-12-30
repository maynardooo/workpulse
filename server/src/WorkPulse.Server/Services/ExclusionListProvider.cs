using Microsoft.Extensions.Logging;

namespace WorkPulse.Server.Services;

/// <summary>
/// Penyedia daftar pengecualian efektif (Fase 5.1, keputusan 0.3).
///
/// Sumber daftar, berurutan:
/// 1. <c>&lt;dataRoot&gt;/exclusions.json</c> bila ada (override operator —
///    di joey: <c>./data/exclusions.json</c>).
/// 2. Default bawaan image (<c>server/exclusions.default.json</c>, di-embed
///    ke assembly) bila file override tidak ada.
///
/// File override dibaca ulang TANPA restart: isi file di-cache bersama
/// tanda (mtime + ukuran), dan dibaca ulang hanya bila tandanya berubah —
/// jadi edit file di joey langsung berlaku di GetConfig/ingest/live
/// berikutnya. File override yang korup / bentuk salah → default dipakai
/// + log error WP-PRV-001 (sekali per versi file; selanjutnya Debug —
/// jangan spam tiap request). File yang tidak ada adalah keadaan normal,
/// bukan error.
/// </summary>
public sealed class ExclusionListProvider
{
    public const string OverrideFileName = "exclusions.json";
    public const string DefaultResourceName = "exclusions.default.json";

    private readonly string? _overridePath;
    private readonly ILogger<ExclusionListProvider>? _logger;
    private readonly IReadOnlyList<ExclusionRule> _defaultRules;
    private readonly object _gate = new();
    private IReadOnlyList<ExclusionRule>? _cachedOverrideRules;
    private string? _cachedSignature;
    private string? _lastErrorSignature;

    /// <param name="dataRoot">Folder data server (WorkPulse:DataRoot).
    /// Null/kosong → tidak ada file override, selalu default.</param>
    public ExclusionListProvider(string? dataRoot, ILogger<ExclusionListProvider>? logger = null)
    {
        _overridePath = string.IsNullOrWhiteSpace(dataRoot)
            ? null
            : Path.Combine(dataRoot, OverrideFileName);
        _logger = logger;
        _defaultRules = LoadEmbeddedDefault();
    }

    /// <summary>Daftar default bawaan image (seed Fase 5.1).</summary>
    public IReadOnlyList<ExclusionRule> DefaultRules => _defaultRules;

    /// <summary>Daftar efektif saat ini: override bila ada dan valid,
    /// default bila tidak ada / tidak valid. Aman dipanggil dari thread
    /// mana pun; baca file hanya saat tanda file berubah.</summary>
    public IReadOnlyList<ExclusionRule> GetRules()
    {
        if (_overridePath is null)
        {
            return _defaultRules;
        }

        FileInfo info;
        try
        {
            info = new FileInfo(_overridePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogLoadErrorOnce("unreadable", $"file override tidak bisa diperiksa: {ex.Message}");
            return _defaultRules;
        }

        lock (_gate)
        {
            if (!info.Exists)
            {
                // File dihapus sesudah pernah ada: buang cache, kembali ke default.
                _cachedOverrideRules = null;
                _cachedSignature = null;
                return _defaultRules;
            }

            var signature = $"{info.LastWriteTimeUtc.Ticks}:{info.Length}";
            if (signature == _cachedSignature && _cachedOverrideRules is not null)
            {
                return _cachedOverrideRules;
            }

            string text;
            try
            {
                text = File.ReadAllText(_overridePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogLoadErrorOnce(signature, $"file override tidak bisa dibaca: {ex.Message}");
                return _defaultRules;
            }

            if (!ExclusionMatcher.TryParseJson(text, out var rules) || rules is null)
            {
                LogLoadErrorOnce(signature, "file override bukan JSON valid / bentuk salah");
                return _defaultRules;
            }

            _cachedSignature = signature;
            _cachedOverrideRules = rules;
            _logger?.LogInformation(
                "Daftar pengecualian dari {File} dipakai ({RuleCount} aturan).",
                OverrideFileName, rules.Count);
            return rules;
        }
    }

    /// <summary>Log error WP-PRV-001 sekali per versi file (tanda); bila file
    /// yang sama gagal dibaca berulang kali, selanjutnya hanya Debug.</summary>
    private void LogLoadErrorOnce(string signature, string detail)
    {
        if (_lastErrorSignature == signature)
        {
            _logger?.LogDebug(
                "Daftar pengecualian: {Detail} (WP-PRV-001, sudah dicatat untuk file ini).",
                detail);
            return;
        }

        _lastErrorSignature = signature;
        _logger?.LogError(
            "Daftar pengecualian: {Detail} — memakai daftar default (WP-PRV-001).",
            detail);
    }

    /// <summary>Muat default dari resource yang di-embed ke assembly
    /// (<c>server/exclusions.default.json</c>). Default yang korup adalah
    /// cacat packaging — gagalkan start dengan jelas (tes menutupi ini),
    /// jangan diam-diam jalan tanpa daftar.</summary>
    private static IReadOnlyList<ExclusionRule> LoadEmbeddedDefault()
    {
        var assembly = typeof(ExclusionListProvider).Assembly;
        using var stream = assembly.GetManifestResourceStream(DefaultResourceName)
            ?? throw new InvalidOperationException(
                $"Resource default {DefaultResourceName} tidak ditemukan di assembly (WP-PRV-001).");
        using var reader = new StreamReader(stream);
        var json = reader.ReadToEnd();
        if (!ExclusionMatcher.TryParseJson(json, out var rules) || rules is null)
        {
            throw new InvalidOperationException(
                $"Resource default {DefaultResourceName} tidak valid (WP-PRV-001).");
        }

        return rules;
    }
}
