using System.Net.Http.Headers;
using System.Text.Json;

namespace WorkPulse.Server.Services;

/// <summary>Hasil Check-for-updates server (WP-UPD-009/010).</summary>
public sealed record GhcrCheckResult(
    bool Ok,
    string? CurrentVersion,
    string? LatestVersion,
    bool UpdateAvailable,
    string? Error,
    string? Code,
    DateTime CheckedAtUtc);

/// <summary>
/// Check-for-updates server via GHCR (rilis v1.0.0; terpisah dari cek
/// Agent, ditempatkan di Pengaturan).
///
/// Dijalankan HANYA saat admin mengklik — server tidak pernah fetch
/// internet sendiri di luar klik ini. Alur: minta token anonim ke
/// ghcr.io lalu daftar tag, ambil tag SemVer stabil tertinggi,
/// bandingkan dengan versi yang sedang jalan. Bila ghcr.io tidak bisa
/// dihubungi atau tidak mengembalikan tag, jawab "tidak bisa mengecek"
/// (WP-UPD-009) — JANGAN pernah berpura-pura sudah terbaru.
/// </summary>
public sealed class GhcrUpdateChecker
{
    private const string TokenUrl =
        "https://ghcr.io/token?scope=repository:maynardooo/workpulse-server:pull";
    private const string TagsUrl =
        "https://ghcr.io/v2/maynardooo/workpulse-server/tags/list";

    private readonly HttpClient _http;
    private readonly RunningVersion _running;
    private readonly ILogger<GhcrUpdateChecker>? _logger;

    public GhcrUpdateChecker(HttpClient http, RunningVersion running, ILogger<GhcrUpdateChecker>? logger = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _running = running ?? throw new ArgumentNullException(nameof(running));
        _logger = logger;
    }

    public async Task<GhcrCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        var checkedAt = DateTime.UtcNow;
        if (!_running.IsKnown || _running.Parsed is null)
        {
            return new GhcrCheckResult(
                Ok: false,
                CurrentVersion: _running.Raw,
                LatestVersion: null,
                UpdateAvailable: false,
                Error: "Versi server tidak diketahui (image tidak membawa WORKPULSE_IMAGE_VERSION).",
                Code: "WP-UPD-010",
                CheckedAtUtc: checkedAt);
        }

        try
        {
            using var tokenRequest = new HttpRequestMessage(HttpMethod.Get, TokenUrl);
            tokenRequest.Headers.Accept.ParseAdd("application/json");
            using var tokenResponse = await _http.SendAsync(tokenRequest, cancellationToken).ConfigureAwait(false);
            if (!tokenResponse.IsSuccessStatusCode)
            {
                _logger?.LogWarning("Check-for-updates: token GHCR dijawab {Status}", tokenResponse.StatusCode);
                return CannotReach(checkedAt);
            }

            string? token;
            using (var tokenDoc = JsonDocument.Parse(
                       await tokenResponse.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false)))
            {
                token = tokenDoc.RootElement.TryGetProperty("token", out var tokenProp)
                    && tokenProp.ValueKind == JsonValueKind.String
                    ? tokenProp.GetString()
                    : null;
            }

            if (string.IsNullOrWhiteSpace(token))
            {
                return CannotReach(checkedAt);
            }

            using var tagsRequest = new HttpRequestMessage(HttpMethod.Get, TagsUrl);
            tagsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            tagsRequest.Headers.Accept.ParseAdd("application/json");
            using var tagsResponse = await _http.SendAsync(tagsRequest, cancellationToken).ConfigureAwait(false);
            if (!tagsResponse.IsSuccessStatusCode)
            {
                _logger?.LogWarning("Check-for-updates: daftar tag GHCR dijawab {Status}", tagsResponse.StatusCode);
                return CannotReach(checkedAt);
            }

            List<string> tags;
            using (var tagsDoc = JsonDocument.Parse(
                       await tagsResponse.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false)))
            {
                if (!tagsDoc.RootElement.TryGetProperty("tags", out var tagsProp)
                    || tagsProp.ValueKind != JsonValueKind.Array)
                {
                    return new GhcrCheckResult(
                        Ok: false,
                        CurrentVersion: _running.Raw,
                        LatestVersion: null,
                        UpdateAvailable: false,
                        Error: "GHCR tidak mengembalikan tag rilis apa pun.",
                        Code: "WP-UPD-009",
                        CheckedAtUtc: checkedAt);
                }

                tags = tagsProp.EnumerateArray()
                    .Where(t => t.ValueKind == JsonValueKind.String)
                    .Select(t => t.GetString()!)
                    .ToList();
            }

            var latest = RunningVersion.HighestStable(tags);
            if (latest is null)
            {
                return new GhcrCheckResult(
                    Ok: false,
                    CurrentVersion: _running.Raw,
                    LatestVersion: null,
                    UpdateAvailable: false,
                    Error: "GHCR tidak mengembalikan tag rilis apa pun.",
                    Code: "WP-UPD-009",
                    CheckedAtUtc: checkedAt);
            }

            return new GhcrCheckResult(
                Ok: true,
                CurrentVersion: _running.Raw,
                LatestVersion: latest.ToString(),
                UpdateAvailable: latest > _running.Parsed,
                Error: null,
                Code: null,
                CheckedAtUtc: checkedAt);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Timeout HttpClient (bukan pembatalan pemanggil): ghcr.io
            // tidak menjawab — jawab "tidak bisa mengecek".
            return CannotReach(checkedAt);
        }
        catch (HttpRequestException ex)
        {
            _logger?.LogWarning(ex, "Check-for-updates: ghcr.io tidak bisa dihubungi");
            return CannotReach(checkedAt);
        }
        catch (JsonException ex)
        {
            _logger?.LogWarning(ex, "Check-for-updates: jawaban GHCR bukan JSON yang diharapkan");
            return CannotReach(checkedAt);
        }
    }

    private GhcrCheckResult CannotReach(DateTime checkedAt)
        => new(
            Ok: false,
            CurrentVersion: _running.Raw,
            LatestVersion: null,
            UpdateAvailable: false,
            Error: "Tidak bisa menghubungi ghcr.io — periksa koneksi internet server.",
            Code: "WP-UPD-009",
            CheckedAtUtc: checkedAt);
}
