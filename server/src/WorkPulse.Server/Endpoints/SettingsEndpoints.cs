using System.Text;
using System.Text.Json;
using WorkPulse.Server.Auth;
using WorkPulse.Server.Services;
using WorkPulse.Server.Storage;

namespace WorkPulse.Server.Endpoints;

/// <summary>Label kategori seperti yang tampil di Settings (bentuk + kata).</summary>
internal static class CategoryDisplayLabels
{
    public static string For(string category) => category switch
    {
        "kerja" => "Produktif",
        "rapat" => "Rapat",
        "pelatihan" => "Pelatihan",
        "non-kerja" => "Tidak produktif",
        "netral" => "Netral",
        "media" => "Media",
        _ => category,
    };
}

/// <summary>
/// Catatan perubahan (audit log) Settings: aktor = username sesi DB,
/// atau "admin" untuk sesi legacy (tanpa username). Teks aksi disimpan
/// sebagai frasa kerja ("mengubah ...") — UI menampilkan "{aktor} {aksi}".
/// </summary>
internal static class AuditLog
{
    public static string Actor(AdminAuthService auth, HttpRequest request)
    {
        var token = request.Cookies[AdminAuthService.CookieName];
        return auth.TryGetSessionUsername(token, out var username) && !string.IsNullOrEmpty(username)
            ? username
            : "admin";
    }
}

/// <summary>
/// Endpoint halaman Settings.
/// Semua di balik middleware sesi admin + CSRF (path /admin/...).
///
/// - GET /admin/me — username sesi saat ini (null untuk sesi legacy).
/// - GET /admin/audit — Catatan perubahan, terbaru dulu (limit 100).
/// - GET /admin/settings-meta — nilai retensi untuk panel Data.
/// - GET /admin/export.csv — unduh CSV aktivitas (dicatat di audit).
/// - POST /admin/record-print — catat "mencetak laporan" (dicatat di audit).
/// - POST /admin/record-csv — catat unduhan CSV laporan/detail PC (dicatat di audit).
/// </summary>
public sealed class SettingsEndpoints
{
    /// <summary>Ringkasan bulanan disimpan 12 bulan (nilai kebijakan).</summary>
    public const int MonthlyRetentionMonths = 12;

    private readonly SqliteStorage _sqlite;
    private readonly AdminAuthService _auth;
    private readonly RetentionOptions _retention;

    public SettingsEndpoints(SqliteStorage sqlite, AdminAuthService auth, RetentionOptions retention)
    {
        _sqlite = sqlite ?? throw new ArgumentNullException(nameof(sqlite));
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _retention = retention ?? throw new ArgumentNullException(nameof(retention));
    }

    public IResult GetMe(HttpRequest request)
    {
        var token = request.Cookies[AdminAuthService.CookieName];
        _auth.TryGetSessionUsername(token, out var username);
        return Results.Ok(new { username });
    }

    public IResult GetAudit()
    {
        var entries = _sqlite.ListAuditEntries().Select(e => new
        {
            id = e.Id,
            actor = e.Actor,
            action = e.Action,
            created_at = e.CreatedAt.ToString("O"),
        });
        return Results.Ok(new { entries });
    }

    /// <summary>
    /// Nilai retensi untuk panel Data. activity_retention_days dari
    /// RetentionOptions yang sebenarnya; monthly_retention_months adalah
    /// nilai kebijakan 12 — CATATAN: belum ada mekanisme rollup bulanan
    /// di server (tidak ada penyimpanan ringkasan bulanan), jadi angka 12
    /// adalah kebijakan yang ditampilkan, bukan perilaku yang sudah ada.
    /// </summary>
    public IResult GetSettingsMeta()
    {
        return Results.Ok(new
        {
            activity_retention_days = _retention.RetentionDays,
            monthly_retention_months = MonthlyRetentionMonths,
        });
    }

    public IResult ExportCsv(HttpRequest request)
    {
        var rows = _sqlite.GetAllActivityLines();
        var sb = new StringBuilder();
        sb.AppendLine("client_id,start,end,dur_seconds,state,app,title");
        foreach (var (clientId, line) in rows)
        {
            sb.Append(CsvField(clientId)).Append(',');
            sb.Append(CsvField(line.Start.ToString("O"))).Append(',');
            sb.Append(CsvField(line.End.ToString("O"))).Append(',');
            sb.Append(line.Dur).Append(',');
            sb.Append(CsvField(SqliteStorage.StateToString(line.State))).Append(',');
            sb.Append(CsvField(line.App)).Append(',');
            sb.Append(CsvField(line.Title)).AppendLine();
        }

        // Setiap unduhan dicatat (spesifikasi): siapa dan kapan. GET dengan
        // efek samping — disengaja, karena alur catat-dulu-baru-unduh rawan
        // balapan (unduhan bisa gagal sesudah dicatat).
        var actor = AuditLog.Actor(_auth, request);
        _sqlite.AddAuditEntry(actor, "mengunduh data CSV");

        // WIB = UTC+7 tetap (tanpa DST); nama berkas memakai tanggal WIB.
        var date = DateTimeOffset.UtcNow.AddHours(7).ToString("yyyy-MM-dd");
        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        return Results.File(bytes, "text/csv", $"workpulse-aktivitas-{date}.csv");
    }

    public IResult RecordPrint(HttpRequest request)
    {
        var actor = AuditLog.Actor(_auth, request);
        _sqlite.AddAuditEntry(actor, "mencetak laporan");
        return Results.Ok(new { ok = true });
    }

    /// <summary>
    /// Catat unduhan CSV dari klien (Laporan / Detail PC) ke audit, dengan
    /// jenis dan nama yang disebutkan pesannya. Butuh sesi admin + CSRF.
    /// Tidak membatalkan unduhan di klien — klien tetap unduh meski catatan
    /// gagal, hanya ditampilkan pesan gagal (data milik admin yang meminta).
    /// </summary>
    public async Task<IResult> RecordCsv(HttpRequest request)
    {
        using var reader = new StreamReader(request.Body, leaveOpen: true);
        var body = await reader.ReadToEndAsync();
        string? type = null;
        string? name = null;
        if (body.Length > 0)
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("type", out var t)) type = t.GetString();
            if (root.TryGetProperty("name", out var n)) name = n.GetString();
        }
        var actor = AuditLog.Actor(_auth, request);
        var csvType = type ?? "csv";
        var label = string.IsNullOrEmpty(name)
            ? csvType
            : $"{csvType} ({name})";
        _sqlite.AddAuditEntry(actor, "mengunduh CSV " + label);
        return Results.Ok(new { ok = true });
    }

    /// <summary>
    /// Penetralisasi formula CSV (OWASP CSV Injection). Setelah trim spasi/
    /// tab di awal (sembunyikan karakter formula), bila nilai diawali
    /// =, +, -, @, |, tab, atau \r → awali nilai asli dengan kutip tunggal
    /// ' (isi nilai tidak dipotong/diubah selain awalan ini).
    /// </summary>
    internal static string NeutralizeFormula(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        var s = value.TrimStart(' ', '\t');
        if (s.Length == 0) return value;
        var c = s[0];
        if (c == '=' || c == '+' || c == '-' || c == '@' || c == '|' || c == '\t' || c == '\r')
            return "'" + value;
        return value;
    }

    internal static string CsvField(string value)
    {
        value = NeutralizeFormula(value);
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
        {
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        return value;
    }
}
