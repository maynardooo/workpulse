using System.Text.Json;
using Microsoft.Extensions.Logging;
using WorkPulse.Server.Auth;
using WorkPulse.Server.Storage;

namespace WorkPulse.Server.Endpoints;

/// <summary>
/// Endpoint enrollment PC kode pairing 6 digit — dibangun di atas PairingStore (sesi in-memory) +
/// TokenStore (kredensial panjang) + PairingNameStore (nama unik).
///
/// - POST /admin/pairing/issue {pc_name} — admin saja (sesi + CSRF via
///   middleware): terbitkan sesi 5 menit; kode 6 digit diganti tiap 30
///   detik; nama harus unik (tidak ada sesi aktif DAN tidak dipakai PC
///   terdaftar). Kode dikembalikan di respons ini + bisa dibaca lagi lewat
///   GET current selama jendela berjalan.
/// - GET /admin/pairing — admin saja: daftar sesi aktif.
/// - GET /admin/pairing/{pcName} — admin saja: kode saat ini + hitung mundur.
/// - POST /admin/pairing/close {pc_name} — admin saja: batalkan sesi.
/// - POST /pairing/verify {pc_name, code} — PUBLIK (tanpa sesi admin;
///   dibebaskan di AdminAuthMiddleware): PC tujuan menukar kode dengan
///   kredensial panjang. Dilindungi batas 3 percobaan + sesi 5 menit +
///   sekali pakai di PairingStore, DITAMBAH batas 5 kode salah per IP per
///   15 menit (M-1, PairingVerifyRateLimiter — meniru pembatas login);
///   semua percobaan dicatat di audit.
///
/// Semua galat memakai kode WP-PAIR-001. Nilai kode TIDAK PERNAH masuk log,
/// audit, maupun respons — kecuali kode saat ini di GET current dan respons
/// issue, yang memang harus dilihat admin.
/// </summary>
public sealed class PairingEndpoints
{
    private readonly PairingStore _pairing;
    private readonly TokenStore _tokenStore;
    private readonly PairingNameStore _names;
    private readonly SqliteStorage _sqlite;
    private readonly AdminAuthService _auth;
    private readonly PairingVerifyRateLimiter _limiter;
    private readonly ILogger<PairingEndpoints> _logger;

    public PairingEndpoints(
        PairingStore pairing,
        TokenStore tokenStore,
        PairingNameStore names,
        SqliteStorage sqlite,
        AdminAuthService auth,
        PairingVerifyRateLimiter limiter,
        ILogger<PairingEndpoints> logger)
    {
        _pairing = pairing ?? throw new ArgumentNullException(nameof(pairing));
        _tokenStore = tokenStore ?? throw new ArgumentNullException(nameof(tokenStore));
        _names = names ?? throw new ArgumentNullException(nameof(names));
        _sqlite = sqlite ?? throw new ArgumentNullException(nameof(sqlite));
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _limiter = limiter ?? throw new ArgumentNullException(nameof(limiter));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IResult> IssuePairingAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var pcName = await ReadPcNameAsync(request, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(pcName))
            return BadPairing("Field 'pc_name' wajib diisi.");
        pcName = pcName.Trim();
        if (pcName.Length > 64)
            return BadPairing("Nama PC maksimal 64 karakter.");

        // Satu enrollment tertunda per nama PC.
        if (_pairing.KodeSekarang(pcName) is not null)
        {
            return Results.Json(
                new { error = $"Nama PC '{pcName}' sudah punya sesi pairing aktif.", code = "WP-PAIR-001" },
                statusCode: 409);
        }

        // Nama harus unik terhadap PC yang sudah terdaftar (nama bebas lagi
        // bila token PC lamanya sudah dicabut).
        if (_names.TryGetClientId(pcName, out var existingId)
            && _tokenStore.IsKnownClient(existingId.ToString("D")))
        {
            return Results.Json(
                new { error = $"Nama PC '{pcName}' sudah dipakai PC terdaftar.", code = "WP-PAIR-001" },
                statusCode: 409);
        }

        var hasil = _pairing.Terbit(pcName);
        var kini = _pairing.KodeSekarang(pcName);
        var actor = AuditLog.Actor(_auth, request);
        _sqlite.AddAuditEntry(actor, $"menerbitkan sesi pairing untuk {pcName}");
        _logger.LogInformation(
            "Sesi pairing untuk '{NamaPc}' diterbitkan oleh '{Actor}' (WP-PAIR-001)", pcName, actor);

        return Results.Json(
            new
            {
                pc_name = pcName,
                client_id = hasil.ClientId.ToString("D"),
                code = hasil.Kode,
                expires_at = hasil.Kadaluwarsa.ToString("O"),
                seconds_left = kini?.SisaDetikJendela ?? 30,
            },
            statusCode: 201);
    }

    public IResult ListPairing()
    {
        var sessions = _pairing.DaftarAktif().Select(namaPc =>
        {
            var kini = _pairing.KodeSekarang(namaPc);
            return new
            {
                pc_name = namaPc,
                expires_at = kini?.Kadaluwarsa.ToString("O"),
                seconds_left = kini?.SisaDetikJendela ?? 0,
            };
        });
        return Results.Ok(new { sessions });
    }

    public IResult GetCurrentPairing(string pcName)
    {
        if (string.IsNullOrWhiteSpace(pcName))
            return BadPairing("Nama PC wajib diisi.");

        var kini = _pairing.KodeSekarang(pcName.Trim());
        if (kini is null)
        {
            return Results.Json(
                new { error = $"Tidak ada sesi pairing aktif untuk '{pcName}'.", code = "WP-PAIR-001" },
                statusCode: 404);
        }

        return Results.Ok(new
        {
            pc_name = pcName.Trim(),
            code = kini.Kode,
            seconds_left = kini.SisaDetikJendela,
            expires_at = kini.Kadaluwarsa.ToString("O"),
        });
    }

    public async Task<IResult> ClosePairingAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var pcName = await ReadPcNameAsync(request, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(pcName))
            return BadPairing("Field 'pc_name' wajib diisi.");
        pcName = pcName.Trim();
        if (pcName.Length > 64)
            return BadPairing("Nama PC maksimal 64 karakter.");

        if (!_pairing.Tutup(pcName))
        {
            return Results.Json(
                new { error = $"Tidak ada sesi pairing aktif untuk '{pcName}'.", code = "WP-PAIR-001" },
                statusCode: 404);
        }

        var actor = AuditLog.Actor(_auth, request);
        _sqlite.AddAuditEntry(actor, $"membatalkan sesi pairing untuk {pcName}");
        _logger.LogInformation(
            "Sesi pairing untuk '{NamaPc}' dibatalkan oleh '{Actor}' (WP-PAIR-001)", pcName, actor);
        return Results.Ok(new { ok = true, pc_name = pcName });
    }

    public async Task<IResult> VerifyPairingAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        // M-1: kunci per IP dicek SEBELUM body dibaca — banjir dari IP yang
        // sudah terkunci ditolak 429 tanpa memakan percobaan sesi.
        var ip = request.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (_limiter.IsLocked(ip))
        {
            var retryAfter = _limiter.LockedRetryAfterSeconds(ip);
            request.HttpContext.Response.Headers.RetryAfter = retryAfter.ToString();
            _logger.LogWarning(
                "Verify pairing ditolak (IP terkunci) dari {Ip} (WP-AUTH-009)", ip);
            return Results.Json(
                new { error = "Terlalu banyak percobaan kode pairing yang salah. Coba lagi sebentar lagi.", code = "WP-AUTH-009" },
                statusCode: 429);
        }

        string? pcName;
        string? code;
        try
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return BadPairing("Body JSON harus berupa object.", reason: "invalid");
            pcName = GetString(doc.RootElement, "pc_name");
            code = GetString(doc.RootElement, "code");
        }
        catch (JsonException)
        {
            return BadPairing("Body JSON tidak valid.", reason: "invalid");
        }

        if (string.IsNullOrWhiteSpace(pcName) || string.IsNullOrWhiteSpace(code))
            return BadPairing("Field 'pc_name' dan 'code' wajib diisi.", reason: "invalid");
        pcName = pcName.Trim();
        code = code.Trim();
        if (pcName.Length > 64)
            return BadPairing("Nama PC maksimal 64 karakter.", reason: "invalid");

        var hasil = _pairing.Verifikasi(pcName, code);
        switch (hasil.Hasil)
        {
            case PairingStore.StatusVerifikasi.Berhasil:
                {
                    var clientId = hasil.ClientId!.Value;
                    string token;
                    try
                    {
                        // Kredensial panjang diterbitkan SEKALI di respons ini —
                        // agent harus menyimpannya sekarang (token.dat).
                        token = _tokenStore.Register(clientId.ToString("D"));
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
                    {
                        _logger.LogError(ex, "Pairing '{NamaPc}' berhasil diverifikasi tapi token tidak bisa diterbitkan", pcName);
                        return Results.Json(
                            new { error = "Pairing berhasil tapi token tidak bisa diterbitkan: file token server tidak bisa ditulis.", code = "WP-PAIR-001" },
                            statusCode: 500);
                    }

                    try
                    {
                        _names.Register(pcName, clientId);
                        // Nama pairing = nama tampil awal di dashboard.
                        // Tanpa ini PC tampil "PC belum bernama" walau
                        // pairing memakai nama (bug trial bersih rc1).
                        _sqlite.SetDisplayName(clientId.ToString("D"), pcName);
                    }
                    catch (IOException ex)
                    {
                        // Nama tidak tercatat tapi enrollment sudah berhasil —
                        // token tetap dikembalikan; nama bisa didaftarkan ulang
                        // lewat pairing berikutnya (tidak memblokir agent).
                        _logger.LogWarning(ex, "Nama PC '{NamaPc}' tidak tercatat setelah pairing berhasil", pcName);
                    }

                    _sqlite.AddAuditEntry("pairing", $"PC {pcName} berhasil pairing (client {clientId:D})");
                    _logger.LogInformation("Pairing PC '{NamaPc}' berhasil (WP-PAIR-001)", pcName);
                    // Verify berhasil — hapus hitungan gagal IP ini (seperti login).
                    _limiter.ResetFailures(ip);
                    return Results.Ok(new { client_id = clientId.ToString("D"), token });
                }
            case PairingStore.StatusVerifikasi.KodeSalah:
                // Satu-satunya hasil yang dihitung ke batas per IP (M-1):
                // menebak kode pada sesi aktif. TidakDitemukan/Kadaluwarsa
                // tidak bisa menebak apa pun.
                _limiter.RecordFailure(ip);
                _sqlite.AddAuditEntry("pairing", $"percobaan pairing PC {pcName} gagal (kode salah)");
                return BadPairing("Kode salah.", reason: "wrong_code");
            case PairingStore.StatusVerifikasi.Kadaluwarsa:
                _sqlite.AddAuditEntry("pairing", $"percobaan pairing PC {pcName} gagal (sesi kedaluwarsa)");
                return BadPairing("Sesi pairing kedaluwarsa.", reason: "expired");
            default: // TidakDitemukan
                _sqlite.AddAuditEntry("pairing", $"percobaan pairing PC {pcName} gagal (tidak ada sesi aktif)");
                return Results.Json(
                    new { error = "Tidak ada sesi pairing aktif untuk PC ini.", code = "WP-PAIR-001", reason = "not_found" },
                    statusCode: 404);
        }
    }

    // ================= Helper =================

    private static IResult BadPairing(string message, string? reason = null, int statusCode = 400)
    {
        return Results.Json(
            new { error = message, code = "WP-PAIR-001", reason },
            statusCode: statusCode);
    }

    private static string? GetString(JsonElement root, string property)
    {
        return root.TryGetProperty(property, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
    }

    private static async Task<string?> ReadPcNameAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        try
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            return GetString(doc.RootElement, "pc_name");
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
