using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace WorkPulse.Server.Auth;

/// <summary>
/// Rate limit ingest + live (M-S5, Fase 2.2; WP-AUTH-009). Sebelumnya hanya
/// login yang punya rate limit (5 gagal/IP/15 menit); POST /ingest dan
/// POST /live tanpa batas — satu client rusak/berniat jahat bisa membanjiri
/// server dengan request tiap 2 detik selamanya (WP-SYNC-006 mencatat banjir
/// 401 yang sama dari sisi client).
///
/// Desain — fixed window per menit UTC, in-memory (satu instance server,
/// sama seperti rate limit login; lihat WP-AUTH-004 untuk batasan restart):
/// - per client_id (dari route): ingest 60/menit, live 120/menit.
///   Live normal = 1 request / 2 detik = 30/menit; batas 4x lipat memberi
///   ruang untuk retry/backoff tanpa memotong client sehat. Ingest normal
///   = ~1 request / 90 detik per tanggal; 60/menit jauh di atas itu.
/// - per IP (semua client dari IP itu, ingest+live digabung): 600/menit.
///   Menutup banjir dengan client_id acak yang lolos dari batas per-client.
///   Di LAN tiap PC punya IP sendiri; 600/menit/IP tidak memotong pemakaian
///   normal (live 30 + ingest ~1 per menit per PC).
/// - Kunci membawa menit UTC ("yyyyMMddHHmm") — saat menit berganti, semua
///   entri lama otomatis basi dan dibersihkan sekaligus (kamus tidak
///   tumbuh tanpa batas).
/// - Respons yang dibatasi: 429 JSON {error, code} + header Retry-After
///   (detik sampai jendela berikutnya). Hitung SEBELUM validasi token/body
///   di endpoint: banjir request tak valid pun dibatasi.
/// </summary>
public sealed class ClientRateLimiter
{
    public const int IngestLimitPerMinute = 60;
    public const int LiveLimitPerMinute = 120;
    public const int IpLimitPerMinute = 600;

    private readonly ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);
    private readonly object _pruneLock = new();
    private string _currentMinute = MinuteKey(DateTimeOffset.UtcNow);

    private static string MinuteKey(DateTimeOffset time) => time.ToString("yyyyMMddHHmm");

    /// <summary>
    /// Coba ambil satu slot ingest untuk client ini. False bila batas
    /// per-client ATAU batas per-IP sudah habis (retryAfterSeconds = detik
    /// sampai jendela berikutnya).
    /// </summary>
    public bool TryAcquireIngest(string clientId, string ip, out int retryAfterSeconds)
    {
        return TryAcquire("ingest", IngestLimitPerMinute, clientId, ip, out retryAfterSeconds);
    }

    /// <summary>
    /// Coba ambil satu slot live untuk client ini. False bila batas
    /// per-client ATAU batas per-IP sudah habis.
    /// </summary>
    public bool TryAcquireLive(string clientId, string ip, out int retryAfterSeconds)
    {
        return TryAcquire("live", LiveLimitPerMinute, clientId, ip, out retryAfterSeconds);
    }

    private bool TryAcquire(string bucket, int clientLimit, string clientId, string ip, out int retryAfterSeconds)
    {
        retryAfterSeconds = 0;
        var now = DateTimeOffset.UtcNow;
        PruneIfMinuteChanged(now);
        var minute = MinuteKey(now);

        // Batas per IP dicek dulu: satu IP tidak boleh membanjiri lewat
        // banyak client_id sekaligus.
        var ipCount = _counts.AddOrUpdate($"ip:{ip}:{minute}", 1, (_, count) => count + 1);
        if (ipCount > IpLimitPerMinute)
        {
            retryAfterSeconds = SecondsUntilNextMinute(now);
            return false;
        }

        var clientCount = _counts.AddOrUpdate($"{bucket}:{clientId}:{minute}", 1, (_, count) => count + 1);
        if (clientCount > clientLimit)
        {
            retryAfterSeconds = SecondsUntilNextMinute(now);
            return false;
        }

        return true;
    }

    private static int SecondsUntilNextMinute(DateTimeOffset now)
    {
        var next = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, TimeSpan.Zero).AddMinutes(1);
        return Math.Max(1, (int)Math.Ceiling((next - now).TotalSeconds));
    }

    private void PruneIfMinuteChanged(DateTimeOffset now)
    {
        var minute = MinuteKey(now);
        if (minute == _currentMinute)
        {
            return;
        }

        lock (_pruneLock)
        {
            if (minute == _currentMinute)
            {
                return;
            }

            // Semua kunci membawa menit lama — basi semua, buang sekaligus.
            _counts.Clear();
            _currentMinute = minute;
        }
    }
}

/// <summary>
/// Middleware rate limit untuk POST /ingest/* dan POST /live/* (M-S5).
/// Dijalankan SETELAH AdminAuthMiddleware (yang sudah membebaskan kedua
/// jalur ini dari cookie admin) dan SEBELUM endpoint — jadi banjir
/// ditolak 429 sebelum body dibaca / token divalidasi.
/// </summary>
public sealed class ClientRateLimitMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ClientRateLimiter _limiter;
    private readonly ILogger<ClientRateLimitMiddleware> _logger;

    public ClientRateLimitMiddleware(RequestDelegate next, ClientRateLimiter limiter, ILogger<ClientRateLimitMiddleware> logger)
    {
        _next = next;
        _limiter = limiter;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        var method = context.Request.Method;

        if (HttpMethods.IsPost(method)
            && (path.StartsWith("/ingest/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/live/", StringComparison.OrdinalIgnoreCase)))
        {
            // client_id = segmen ke-2 (/ingest/{id}/... atau /live/{id}).
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var clientId = segments.Length >= 2 ? segments[1] : string.Empty;
            var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var isLive = path.StartsWith("/live/", StringComparison.OrdinalIgnoreCase);

            int retryAfter;
            var allowed = isLive
                ? _limiter.TryAcquireLive(clientId, ip, out retryAfter)
                : _limiter.TryAcquireIngest(clientId, ip, out retryAfter);

            if (!allowed)
            {
                // WP-AUTH-009. Jangan log token/body — hanya client + IP.
                _logger.LogWarning(
                    "Rate limit {Bucket} terlampaui untuk client '{ClientId}' dari {Ip} (WP-AUTH-009)",
                    isLive ? "live" : "ingest", clientId, ip);
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.Response.ContentType = "application/json";
                context.Response.Headers.RetryAfter = retryAfter.ToString();
                await context.Response.WriteAsync(
                    """{"error":"Terlalu banyak permintaan. Coba lagi sebentar lagi.","code":"WP-AUTH-009"}""");
                return;
            }
        }

        await _next(context);
    }
}
