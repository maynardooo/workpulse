using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WorkPulse.Server.Auth;
using WorkPulse.Server.Models;
using WorkPulse.Server.Storage;

namespace WorkPulse.Server.Endpoints;

/// <summary>
/// Aturan produktivitas + inventaris aplikasi (Fase 1, arah baru 25 Des 2026):
/// aturan disimpan di SQLite (tabel app_rules + productivity_settings),
/// BUKAN file rules.json. GET /rules menyajikan aturan tersimpan dalam
/// bentuk yang sama seperti yang dibaca category.js (appRules/domainRules/
/// titleRules + workHours + whitelist). POST /rules untuk tambah/ubah/hapus.
/// GET /inventory membangun daftar aplikasi dari activity_lines yang sudah
/// mengalir — tanpa perubahan client, tanpa scan registry.
/// Semua endpoint ini endpoint minimal-API biasa; middleware login (dibangun
/// subagent lain, di-wire koordinator ke Program.cs) yang melindunginya.
/// Registrasi (oleh koordinator, di Program.cs): lihat snippet di laporan.
/// </summary>
public sealed class RulesEndpoints
{
    private readonly SqliteStorage _sqlite;
    private readonly ILogger<RulesEndpoints> _logger;
    private readonly AdminAuthService? _auth;

    public RulesEndpoints(SqliteStorage sqlite, ILogger<RulesEndpoints>? logger = null, AdminAuthService? auth = null)
    {
        _sqlite = sqlite;
        _logger = logger ?? NullLogger<RulesEndpoints>.Instance;
        // Opsional: tes langsung (new RulesEndpoints(storage)) tidak punya
        // sesi — aktor audit jatuh ke "admin". DI menyuntikkan auth.
        _auth = auth;
    }

    /// <summary>Aktor audit: username sesi, atau "admin" bila tanpa auth/sesi.</summary>
    private string Actor(HttpRequest request)
    {
        return _auth is null ? "admin" : AuditLog.Actor(_auth, request);
    }

    // ---------- GET /rules ----------
    public IResult GetRules()
    {
        _sqlite.EnsureProductivitySeeded();
        return Results.Ok(BuildDocument());
    }

    /// <summary>Dokumen aturan dalam bentuk yang dibaca category.js / laporan.js.</summary>
    public Dictionary<string, object?> BuildDocument()
    {
        var rows = _sqlite.GetAppRules();
        var settings = _sqlite.GetProductivitySettings();
        string Get(string key, string fallback) => settings.TryGetValue(key, out var v) ? v : fallback;
        var workMinutes = int.TryParse(Get("workMinutesPerDay", "480"), out var wm) ? wm : 480;

        List<Dictionary<string, string>> OfKind(string kind, string patternKey) => rows
            .Where(r => r.Kind == kind)
            .Select(r => new Dictionary<string, string> { [patternKey] = r.Pattern, ["category"] = r.Category })
            .ToList();

        return new Dictionary<string, object?>
        {
            ["version"] = Get("version", ProductivitySeed.Version),
            ["effectiveDate"] = Get("effectiveDate", ProductivitySeed.EffectiveDate),
            ["workHours"] = new Dictionary<string, object>
            {
                ["start"] = Get("workHoursStart", "08:00"),
                ["end"] = Get("workHoursEnd", "17:00"),
                ["breakStart"] = Get("breakStart", "12:00"),
                ["breakEnd"] = Get("breakEnd", "13:00"),
                ["workMinutesPerDay"] = workMinutes,
            },
            ["meetingCountsAsWork"] = Get("meetingCountsAsWork", "true") == "true",
            ["mediaCountsAsWork"] = Get("mediaCountsAsWork", "false") == "true",
            ["trainingWhitelist"] = new Dictionary<string, object>
            {
                ["urls"] = ParseStringArray(Get("trainingWhitelistUrls", "[]")),
                ["channels"] = ParseStringArray(Get("trainingWhitelistChannels", "[]")),
                ["domains"] = ParseStringArray(Get("trainingWhitelistDomains", "[]")),
            },
            ["unknownBrowserTabCategory"] = Get("unknownBrowserTabCategory", "belum-dikategorikan"),
            ["appRules"] = OfKind("app", "app"),
            ["domainRules"] = OfKind("domain", "domain"),
            ["titleRules"] = OfKind("title", "contains"),
            ["mediaApps"] = ProductivitySeed.MediaApps.ToList(),
            ["categoryLabels"] = new Dictionary<string, string>(ProductivitySeed.CategoryLabels),
        };
    }

    private static List<string> ParseStringArray(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>();
        }
        catch (JsonException)
        {
            return new List<string>();
        }
    }

    // ---------- POST /rules ----------
    /// <summary>
    /// Body yang diterima:
    ///   { "action": "upsert", "kind": "app"|"domain"|"title",
    ///     "pattern": "...", "category": "kerja"|... }
    ///   { "action": "delete", "kind": "...", "pattern": "..." }
    ///   { "action": "replace", "rules": { &lt;dokumen lengkap seperti GET /rules&gt; } }
    ///   { &lt;dokumen lengkap tanpa action&gt; }  → dianggap replace.
    /// Mengembalikan dokumen aturan terbaru (seperti GET /rules).
    /// </summary>
    public async Task<IResult> PostRules(HttpRequest request)
    {
        JsonElement body;
        try
        {
            body = await JsonSerializer.DeserializeAsync<JsonElement>(request.Body);
        }
        catch (JsonException ex)
        {
            return Results.BadRequest(new { error = $"Body bukan JSON yang valid: {ex.Message}" });
        }

        var action = body.TryGetProperty("action", out var a) ? a.GetString() : null;
        try
        {
            switch (action)
            {
                case "upsert":
                    {
                        var kind = RequiredString(body, "kind");
                        var pattern = RequiredString(body, "pattern");
                        var category = RequiredString(body, "category");
                        _sqlite.EnsureProductivitySeeded();
                        var normalizedPattern = SqliteStorage.NormalizeRulePattern(kind, pattern);
                        var existed = _sqlite.GetAppRules().Any(r =>
                            r.Kind == kind && r.Pattern == normalizedPattern);
                        _sqlite.UpsertAppRule(kind, pattern, category);
                        var actor = Actor(request);
                        var label = CategoryDisplayLabels.For(category);
                        _sqlite.AddAuditEntry(actor, existed
                            ? $"mengubah {normalizedPattern} jadi {label}"
                            : $"menambah aturan {normalizedPattern} jadi {label}");
                        _logger.LogInformation("Aturan produktivitas diubah: upsert {Kind}:{Pattern} -> {Category}", kind, pattern, category);
                        break;
                    }
                case "delete":
                    {
                        var kind = RequiredString(body, "kind");
                        var pattern = RequiredString(body, "pattern");
                        _sqlite.EnsureProductivitySeeded();
                        if (!_sqlite.DeleteAppRule(kind, pattern))
                        {
                            return Results.NotFound(new { error = $"Aturan '{kind}:{pattern}' tidak ditemukan." });
                        }
                        var actor = Actor(request);
                        _sqlite.AddAuditEntry(actor, $"menghapus aturan {SqliteStorage.NormalizeRulePattern(kind, pattern)}");
                        _logger.LogInformation("Aturan produktivitas dihapus: {Kind}:{Pattern}", kind, pattern);
                        break;
                    }
                case "replace":
                    {
                        if (!body.TryGetProperty("rules", out var rulesEl))
                        {
                            return Results.BadRequest(new { error = "action=replace butuh field 'rules' berisi dokumen aturan lengkap." });
                        }
                        var count = ReplaceFromDocument(rulesEl);
                        _sqlite.AddAuditEntry(Actor(request), "mengganti seluruh aturan kategori");
                        _logger.LogInformation("Aturan produktivitas diganti (replace): {Count} aturan", count);
                        break;
                    }
                case null:
                    {
                        // Dokumen lengkap tanpa action -> replace.
                        var count = ReplaceFromDocument(body);
                        _sqlite.AddAuditEntry(Actor(request), "mengganti seluruh aturan kategori");
                        _logger.LogInformation("Aturan produktivitas diganti (replace): {Count} aturan", count);
                        break;
                    }
                default:
                    return Results.BadRequest(new { error = $"action '{action}' tidak dikenal. Gunakan upsert, delete, atau replace." });
            }
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }

        return Results.Ok(BuildDocument());
    }

    private int ReplaceFromDocument(JsonElement doc)
    {
        _sqlite.EnsureProductivitySeeded();
        var rules = new List<AppRuleRow>();
        foreach (var (kind, key) in new[] { ("app", "app"), ("domain", "domain"), ("title", "contains") })
        {
            if (!doc.TryGetProperty(kind + "Rules", out var list)) continue;
            foreach (var item in list.EnumerateArray())
            {
                var pattern = item.TryGetProperty(key, out var p) ? p.GetString() : null;
                var category = item.TryGetProperty("category", out var c) ? c.GetString() : null;
                if (string.IsNullOrWhiteSpace(pattern) || string.IsNullOrWhiteSpace(category)) continue;
                rules.Add(new AppRuleRow(kind, pattern, category, "admin", DateTimeOffset.UtcNow.ToString("O")));
            }
        }
        var settings = new List<KeyValuePair<string, string>>();
        if (doc.TryGetProperty("workHours", out var wh))
        {
            PutSetting(settings, wh, "start", "workHoursStart");
            PutSetting(settings, wh, "end", "workHoursEnd");
            PutSetting(settings, wh, "breakStart", "breakStart");
            PutSetting(settings, wh, "breakEnd", "breakEnd");
            if (wh.TryGetProperty("workMinutesPerDay", out var wmp) && wmp.TryGetInt32(out var wmi))
            {
                settings.Add(new KeyValuePair<string, string>("workMinutesPerDay", wmi.ToString()));
            }
        }
        if (doc.TryGetProperty("version", out var v) && v.GetString() is { } vs)
        {
            settings.Add(new KeyValuePair<string, string>("version", vs));
        }
        if (doc.TryGetProperty("effectiveDate", out var ed) && ed.GetString() is { } eds)
        {
            settings.Add(new KeyValuePair<string, string>("effectiveDate", eds));
        }
        if (doc.TryGetProperty("meetingCountsAsWork", out var mcw))
        {
            settings.Add(new KeyValuePair<string, string>("meetingCountsAsWork", mcw.GetBoolean() ? "true" : "false"));
        }
        if (doc.TryGetProperty("mediaCountsAsWork", out var mdw))
        {
            settings.Add(new KeyValuePair<string, string>("mediaCountsAsWork", mdw.GetBoolean() ? "true" : "false"));
        }
        if (doc.TryGetProperty("trainingWhitelist", out var wl))
        {
            PutWhitelist(settings, wl, "urls", "trainingWhitelistUrls");
            PutWhitelist(settings, wl, "channels", "trainingWhitelistChannels");
            PutWhitelist(settings, wl, "domains", "trainingWhitelistDomains");
        }
        _sqlite.ReplaceProductivityRules(rules, settings);
        return rules.Count;
    }

    private static void PutSetting(List<KeyValuePair<string, string>> settings, JsonElement obj, string jsonKey, string settingKey)
    {
        if (obj.TryGetProperty(jsonKey, out var el) && el.GetString() is { } s)
        {
            settings.Add(new KeyValuePair<string, string>(settingKey, s));
        }
    }

    private static void PutWhitelist(List<KeyValuePair<string, string>> settings, JsonElement wl, string jsonKey, string settingKey)
    {
        if (wl.TryGetProperty(jsonKey, out var el) && el.ValueKind == JsonValueKind.Array)
        {
            settings.Add(new KeyValuePair<string, string>(settingKey, el.GetRawText()));
        }
    }

    private static string RequiredString(JsonElement body, string key)
    {
        if (body.TryGetProperty(key, out var el) && el.GetString() is { } s && !string.IsNullOrWhiteSpace(s))
        {
            return s;
        }
        throw new ArgumentException($"Field '{key}' wajib diisi.");
    }

    // ---------- GET /inventory ----------
    public IResult GetInventory()
    {
        var all = _sqlite.GetInventoryAll();
        var byClient = _sqlite.GetInventoryByClient();
        return Results.Ok(new
        {
            all = all.Select(a => new
            {
                app = a.App,
                intervals = a.Intervals,
                total_seconds = a.TotalSeconds,
                last_seen = a.LastSeen,
                sample_titles = a.SampleTitles,
                client_count = a.ClientCount,
            }).ToList(),
            by_client = byClient.Select(c => new
            {
                client_id = c.ClientId,
                hostname = c.Hostname,
                apps = c.Apps.Select(a => new
                {
                    app = a.App,
                    intervals = a.Intervals,
                    total_seconds = a.TotalSeconds,
                    last_seen = a.LastSeen,
                    sample_titles = a.SampleTitles,
                }).ToList(),
            }).ToList(),
        });
    }
}
