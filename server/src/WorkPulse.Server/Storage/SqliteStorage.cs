using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WorkPulse.Server.Auth;
using WorkPulse.Server.Models;

namespace WorkPulse.Server.Storage;

/// <summary>
/// Read-model SQLite tanpa EF Core. Query SQL mentah saja.
/// Tabel activity_lines dengan UNIQUE constraint untuk dedupe.
/// Tabel client_last_seen untuk melacak waktu upload terakhir per klien.
/// JSONL adalah sumber kebenaran; SQLite dapat di-rebuild ulang penuh dari JSONL.
/// </summary>
public sealed class SqliteStorage : IDisposable
{
    private readonly SqliteConnection _connection;

    /// <summary>
    /// SATU kunci untuk SEMUA operasi yang memakai _connection.
    /// Microsoft.Data.Sqlite tidak thread-safe: satu SqliteConnection yang
    /// dipakai bersamaan dari thread berbeda merusak daftar command internal
    /// (NullReferenceException di SqliteConnection.RemoveCommand — bug
    /// 2026-12-25: GET /clients, /latest, /timeline 500 saat ingest menulis
    /// bersamaan dengan baca). Kunci per tabel TIDAK cukup: dua operasi ke
    /// tabel berbeda tetap bertabrakan di koneksi yang sama. Karena itu
    /// setiap metode publik di kelas ini mengunci _gate, termasuk transaksi
    /// (InsertLinesBulk) supaya atomik. lock di C# reentrant, jadi
    /// RebuildFromJsonl boleh memanggil metode terkunci lainnya.
    /// </summary>
    private readonly object _gate = new();
    private bool _disposed;
    private readonly ILogger<SqliteStorage> _logger;

    /// <summary>Konstruktor lama (tanpa logger): log rebuild dibuang.</summary>
    public SqliteStorage(string dbPath)
        : this(dbPath, null)
    {
    }

    /// <summary>Konstruktor dengan logger (H-S2): baris JSONL beracun yang
    /// dilewati saat rebuild dicatat lewat logger ini.</summary>
    public SqliteStorage(string dbPath, ILogger<SqliteStorage>? logger)
    {
        _logger = logger ?? NullLogger<SqliteStorage>.Instance;

        var dir = Path.GetDirectoryName(dbPath)!;
        Directory.CreateDirectory(dir);

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();

        _connection = new SqliteConnection(connectionString);
        _connection.Open();
        EnsureSchema();
        EnsureProductivitySeeded();
    }

    private void EnsureSchema()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS activity_lines (
                client_id TEXT NOT NULL,
                start TEXT NOT NULL,
                end TEXT NOT NULL,
                dur INTEGER NOT NULL,
                state TEXT NOT NULL,
                app TEXT NOT NULL,
                title TEXT NOT NULL,
                tag TEXT NULL,
                UNIQUE(client_id, start, end, state, app, title)
            );

            CREATE TABLE IF NOT EXISTS client_last_seen (
                client_id TEXT PRIMARY KEY,
                last_seen TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS discovered_clients (
                client_id TEXT PRIMARY KEY,
                hostname TEXT NOT NULL,
                lan_ip TEXT NOT NULL,
                version TEXT NOT NULL,
                first_seen TEXT NOT NULL,
                last_seen TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS live_config (
                client_id TEXT PRIMARY KEY,
                live_interval_ms INTEGER NOT NULL
            );

            -- Versi agent per client, dilaporkan lewat POST /live
            -- (field opsional agent_version). Tabel BARU — CREATE TABLE IF
            -- NOT EXISTS aman untuk DB yang sudah ada (tidak ada data lama
            -- yang dihapus, tidak ada kolom yang diubah). TIDAK pernah
            -- dibersihkan oleh RebuildFromJsonl, seperti live_config:
            -- versi bertahan lewat restart server/container.
            CREATE TABLE IF NOT EXISTS client_agent_versions (
                client_id TEXT PRIMARY KEY,
                agent_version TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            -- Selisih jam per client vs jam server (UTC), dilaporkan lewat
            -- POST /live (field clock_* opsional). CREATE TABLE IF NOT
            -- EXISTS aman untuk DB yang sudah ada. TIDAK pernah dibersihkan
            -- oleh RebuildFromJsonl, seperti client_agent_versions: offset
            -- terakhir bertahan lewat restart server/container.
            CREATE TABLE IF NOT EXISTS client_clock_offsets (
                client_id TEXT PRIMARY KEY,
                offset_seconds REAL NOT NULL,
                client_time TEXT NOT NULL,
                server_time TEXT NOT NULL,
                threshold_seconds INTEGER NOT NULL,
                exceeds_threshold INTEGER NOT NULL,
                sync_status TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            -- Nama tampilan (alias) client, diatur admin dari dashboard
            -- (POST /clients/{id}/rename). TIDAK pernah dibersihkan oleh
            -- RebuildFromJsonl — alias bertahan lewat restart container,
            -- seperti live_config. Tanpa alias, dashboard memakai hostname.
            CREATE TABLE IF NOT EXISTS client_display_names (
                client_id TEXT PRIMARY KEY,
                display_name TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            -- Aturan produktivitas (Fase 1, ganti rules.json): pola -> kategori.
            -- kind: 'app' (nama exe) | 'domain' (domain tab browser) | 'title'
            -- (substring judul tab — HANYA pola judul khas, mis. SIPD).
            -- Pola disimpan huruf kecil semua. PRIMARY KEY (kind, pattern).
            CREATE TABLE IF NOT EXISTS app_rules (
                kind TEXT NOT NULL,
                pattern TEXT NOT NULL,
                category TEXT NOT NULL,
                source TEXT NOT NULL DEFAULT 'seed',
                updated_at TEXT NOT NULL,
                PRIMARY KEY (kind, pattern)
            );

            -- Pengaturan produktivitas (jam kerja, whitelist, dsb) sebagai
            -- key-value. Whitelist disimpan sebagai JSON array.
            CREATE TABLE IF NOT EXISTS productivity_settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            -- Akun admin (M-S4, Fase 2.3/2.9): username + hash kata sandi
            -- ber-salt PBKDF2 (format pbkdf2:iterasi:garam:hash, lihat
            -- Auth/AdminAccounts.cs). CREATE TABLE IF NOT EXISTS aman untuk
            -- DB lama; TIDAK pernah dibersihkan RebuildFromJsonl (seperti
            -- live_config) — akun bertahan lewat restart container.
            CREATE TABLE IF NOT EXISTS admin_accounts (
                username TEXT PRIMARY KEY,
                password_hash TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                is_main_admin INTEGER NOT NULL DEFAULT 0,
                first_login INTEGER NOT NULL DEFAULT 0
            );

            -- Catatan perubahan Settings (audit log): siapa mengubah apa,
            -- kapan. TIDAK pernah dibersihkan RebuildFromJsonl maupun
            -- retensi — catatan audit bertahan seperti akun admin.
            CREATE TABLE IF NOT EXISTS audit_log (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                actor TEXT NOT NULL,
                action TEXT NOT NULL,
                created_at TEXT NOT NULL
            );

            -- Indeks (M-S3, Fase 1.3): hanya untuk kolom yang dipakai query
            -- live/laporan pada activity_lines. IF NOT EXISTS = idempotent:
            -- berlaku untuk DB baru maupun DB lama saat konstruktor jalan.
            -- Timeline/latest TIDAK butuh indeks baru: sudah dilayani
            -- autoindex UNIQUE (client_id, start, ...) — EXPLAIN QUERY
            -- PLAN menunjukkan SEARCH, bukan SCAN.
            -- idx_activity_app_end_client_title: FillSampleTitles
            -- (WHERE app = ? [+ client_id = ?] ORDER BY end DESC LIMIT 3).
            -- Sebelumnya SCAN + 2 temp B-tree (18-63 ms @270rb baris);
            -- sesudahnya SEARCH via covering index, <1 ms.
            CREATE INDEX IF NOT EXISTS idx_activity_app_end_client_title
                ON activity_lines (app, end, client_id, title);
            -- idx_activity_app_agg: inventaris (GROUP BY app / GROUP BY
            -- client_id, app + SUM(dur), MAX(end), COUNT(DISTINCT
            -- client_id)). Covering index: scan indeks saja tanpa sentuh
            -- tabel, tanpa temp B-tree untuk GROUP BY (212-351 ms ->
            -- 62-68 ms @270rb baris).
            CREATE INDEX IF NOT EXISTS idx_activity_app_agg
                ON activity_lines (app, client_id, dur, end);
        ";
        cmd.ExecuteNonQuery();

        // Migrasi kolom admin_accounts untuk DB lama (Tugas B): kolom baru
        // tidak ada di CREATE TABLE IF NOT EXISTS di atas bila tabelnya
        // sudah dibuat sebelum Tugas B.
        EnsureAdminAccountColumns();
    }

    /// <summary>
    /// Migrasi aman kolom admin_accounts untuk DB lama (Tugas B): DB yang
    /// dibuat sebelum kolom is_main_admin / first_login ada tetap jalan —
    /// kolom ditambah bila belum ada, data TIDAK dihapus. Dipanggil dari
    /// EnsureSchema (konstruktor). Error "duplicate column" diabaikan
    /// (kolom sudah ditambah proses lain di antara PRAGMA dan ALTER).
    /// </summary>
    private void EnsureAdminAccountColumns()
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var pragma = _connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(admin_accounts)";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
            {
                existing.Add(reader.GetString(1));
            }
        }

        foreach (var (column, definition) in new[]
        {
            ("is_main_admin", "is_main_admin INTEGER NOT NULL DEFAULT 0"),
            ("first_login", "first_login INTEGER NOT NULL DEFAULT 0"),
        })
        {
            if (existing.Contains(column))
            {
                continue;
            }

            try
            {
                using var alter = _connection.CreateCommand();
                alter.CommandText = $"ALTER TABLE admin_accounts ADD COLUMN {definition}";
                alter.ExecuteNonQuery();
            }
            catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
            {
                // Kolom sudah ditambah proses lain — aman diabaikan.
            }
        }
    }

    public bool LineExists(string clientId, ActivityLine line)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                SELECT COUNT(*) FROM activity_lines
                WHERE client_id = @client_id AND start = @start AND end = @end
                  AND state = @state AND app = @app AND title = @title";
            cmd.Parameters.AddWithValue("@client_id", clientId);
            cmd.Parameters.AddWithValue("@start", line.Start.ToString("O"));
            cmd.Parameters.AddWithValue("@end", line.End.ToString("O"));
            cmd.Parameters.AddWithValue("@state", StateToString(line.State));
            cmd.Parameters.AddWithValue("@app", line.App);
            cmd.Parameters.AddWithValue("@title", line.Title);

            var result = cmd.ExecuteScalar();
            return result is not null && Convert.ToInt64(result) > 0;
        }
    }

    public bool InsertLine(string clientId, ActivityLine line)
    {
        lock (_gate)
        {
            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO activity_lines (client_id, start, end, dur, state, app, title, tag)
                    VALUES (@client_id, @start, @end, @dur, @state, @app, @title, NULL)";
                cmd.Parameters.AddWithValue("@client_id", clientId);
                cmd.Parameters.AddWithValue("@start", line.Start.ToString("O"));
                cmd.Parameters.AddWithValue("@end", line.End.ToString("O"));
                cmd.Parameters.AddWithValue("@dur", line.Dur);
                cmd.Parameters.AddWithValue("@state", StateToString(line.State));
                cmd.Parameters.AddWithValue("@app", line.App);
                cmd.Parameters.AddWithValue("@title", line.Title);

                var rows = cmd.ExecuteNonQuery();
                return rows > 0;
            }
            catch (SqliteException ex) when (IsUniqueConstraintViolation(ex))
            {
                return false;
            }
        }
    }

    private static bool IsUniqueConstraintViolation(SqliteException ex)
    {
        // SQLITE_CONSTRAINT_UNIQUE (2067): baris sudah ada (dedupe).
        // Kode constraint lain (mis. NOT NULL = 1299) adalah error nyata
        // dan harus naik ke pemanggil, bukan ditelan sebagai duplikat.
        return ex.SqliteExtendedErrorCode == 2067;
    }

    public void UpdateLastSeen(string clientId)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO client_last_seen (client_id, last_seen) VALUES (@client_id, @last_seen)
                ON CONFLICT(client_id) DO UPDATE SET last_seen = @last_seen";
            cmd.Parameters.AddWithValue("@client_id", clientId);
            cmd.Parameters.AddWithValue("@last_seen", now);
            cmd.ExecuteNonQuery();
        }
    }

    public List<(string ClientId, string LastSeen)> GetClientsWithLastSeen()
    {
        var result = new List<(string, string)>();
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT client_id, last_seen FROM client_last_seen ORDER BY last_seen DESC";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add((reader.GetString(0), reader.GetString(1)));
            }
        }
        return result;
    }

    /// <summary>
    /// Mencatat/memperbarui satu client yang terdeteksi lewat discovery LAN.
    /// first_seen dipertahankan dari pengumuman pertama; last_seen selalu
    /// diperbarui. Dikunci dengan _gate (kunci tunggal semua operasi storage)
    /// karena satu koneksi SQLite dipakai juga oleh listener discovery
    /// (thread latar) di samping thread request HTTP.
    /// </summary>
    public void UpsertDiscovered(string clientId, string hostname, string lanIp, string version)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO discovered_clients (client_id, hostname, lan_ip, version, first_seen, last_seen)
                VALUES (@client_id, @hostname, @lan_ip, @version, @now, @now)
                ON CONFLICT(client_id) DO UPDATE SET
                    hostname = excluded.hostname,
                    lan_ip = excluded.lan_ip,
                    version = excluded.version,
                    last_seen = excluded.last_seen";
            cmd.Parameters.AddWithValue("@client_id", clientId);
            cmd.Parameters.AddWithValue("@hostname", hostname);
            cmd.Parameters.AddWithValue("@lan_ip", lanIp);
            cmd.Parameters.AddWithValue("@version", version);
            cmd.Parameters.AddWithValue("@now", now);
            cmd.ExecuteNonQuery();
        }
    }

    public List<(string ClientId, string Hostname, string LanIp, string Version, string FirstSeen, string LastSeen)> GetDiscoveredClients()
    {
        var result = new List<(string, string, string, string, string, string)>();
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT client_id, hostname, lan_ip, version, first_seen, last_seen FROM discovered_clients ORDER BY last_seen DESC";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add((
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5)));
            }
        }
        return result;
    }

    public ActivityLine? GetLatestToday(string clientId, string today)
    {
        // Jendela dalam WIB (+07:00): `start`/`end` disimpan sebagai ISO "O"
        // dengan offset client (+07:00), jadi perbandingan string memilih baris
        // berdasarkan tanggal lokalnya (WIB) — selaras dengan GetLatest yang
        // memakai tanggal WIB (S6). Offset +00:00 yang lama salah di batas
        // hari (baris 23:59:59.9999999+07:00 terbuang).
        // Overlap, bukan start-based (seperti GetTimeline): interval yang mulai
        // hari sebelumnya dan berlanjut melewati tengah malam adalah aktivitas
        // hari ini sampai jam berakhirnya — start-based mengembalikan 404 yang
        // salah untuk hari itu.
        var startOfDay = $"{today}T00:00:00.0000000+07:00";
        var endOfDay = $"{today}T23:59:59.9999999+07:00";

        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                SELECT start, end, dur, state, app, title FROM activity_lines
                WHERE client_id = @client_id AND start <= @end_of_day AND end >= @start_of_day
                ORDER BY end DESC LIMIT 1";
            cmd.Parameters.AddWithValue("@client_id", clientId);
            cmd.Parameters.AddWithValue("@start_of_day", startOfDay);
            cmd.Parameters.AddWithValue("@end_of_day", endOfDay);

            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;

            return new ActivityLine
            {
                Start = DateTimeOffset.Parse(reader.GetString(0)),
                End = DateTimeOffset.Parse(reader.GetString(1)),
                Dur = reader.GetInt32(2),
                State = ParseState(reader.GetString(3)),
                App = reader.GetString(4),
                Title = reader.GetString(5)
            };
        }
    }

    public List<ActivityLine> GetTimeline(string clientId, string date)
    {
        var result = new List<ActivityLine>();
        // Jendela WIB — lihat komentar di GetLatestToday (S6).
        // Overlap, bukan start-based: interval yang mulai hari sebelumnya dan
        // berlanjut melewati tengah malam harus ikut kembali — frontend
        // (laporan.js, dailyClippedRows) memotongnya di batas hari.
        var startOfDay = $"{date}T00:00:00.0000000+07:00";
        var endOfDay = $"{date}T23:59:59.9999999+07:00";

        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                SELECT start, end, dur, state, app, title FROM activity_lines
                WHERE client_id = @client_id AND start <= @end_of_day AND end >= @start_of_day
                ORDER BY start ASC";
            cmd.Parameters.AddWithValue("@client_id", clientId);
            cmd.Parameters.AddWithValue("@start_of_day", startOfDay);
            cmd.Parameters.AddWithValue("@end_of_day", endOfDay);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add(new ActivityLine
                {
                    Start = DateTimeOffset.Parse(reader.GetString(0)),
                    End = DateTimeOffset.Parse(reader.GetString(1)),
                    Dur = reader.GetInt32(2),
                    State = ParseState(reader.GetString(3)),
                    App = reader.GetString(4),
                    Title = reader.GetString(5)
                });
            }
        }
        return result;
    }

    /// <summary>Semua baris aktivitas (untuk ekspor CSV Settings), urut start.</summary>
    public List<(string ClientId, ActivityLine Line)> GetAllActivityLines()
    {
        var result = new List<(string, ActivityLine)>();
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                SELECT client_id, start, end, dur, state, app, title FROM activity_lines
                ORDER BY start ASC";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add((reader.GetString(0), new ActivityLine
                {
                    Start = DateTimeOffset.Parse(reader.GetString(1)),
                    End = DateTimeOffset.Parse(reader.GetString(2)),
                    Dur = reader.GetInt32(3),
                    State = ParseState(reader.GetString(4)),
                    App = reader.GetString(5),
                    Title = reader.GetString(6)
                }));
            }
        }
        return result;
    }

    public void ClearActivityLines()
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM activity_lines";
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Retensi (M-O4, Fase 1.4): hapus baris activity_lines yang start-nya
    /// lebih tua dari cutoff. Mengembalikan jumlah baris yang terhapus.
    /// Hanya menyentuh activity_lines — client_last_seen, live_config,
    /// app_rules, alias, versi agent, dan discovered_clients TIDAK pernah
    /// dihapus di sini (bukan data aktivitas).
    /// `datetime(start)` menormalkan offset ke UTC sebelum membandingkan,
    /// jadi baris lama ber-offset +00:00 (sebelum perbaikan S6) tetap
    /// dibandingkan dengan benar — perbandingan string mentah akan salah
    /// di dekat cutoff untuk offset yang berbeda. datetime() di kolom
    /// membuat indeks tidak terpakai (SCAN); itu disengaja — sweep hanya
    /// sekali sehari, kebenaran lebih penting dari kecepatan di sini.
    /// </summary>
    public int DeleteActivityOlderThan(DateTimeOffset cutoff)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM activity_lines WHERE datetime(start) < datetime(@cutoff)";
            cmd.Parameters.AddWithValue("@cutoff", cutoff.ToString("O"));
            return cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Rebuild activity_lines dari semua berkas JSONL di data root.
    /// JSONL adalah sumber kebenaran; SQLite read-model dapat di-rebuild ulang penuh.
    /// Dipakai saat startup jika DB hilang, dan untuk test.
    /// </summary>
    public void RebuildFromJsonl(string dataRoot)
    {
        // lock reentrant: ClearActivityLines + InsertLinesBulk mengunci _gate lagi.
        lock (_gate)
        {
            ClearActivityLines();

            if (!Directory.Exists(dataRoot)) return;

            foreach (var clientDir in Directory.GetDirectories(dataRoot))
            {
                var clientId = Path.GetFileName(clientDir);
                if (clientId is null) continue;

                foreach (var jsonlPath in Directory.GetFiles(clientDir, "activity_*.jsonl"))
                {
                    var fileName = Path.GetFileName(jsonlPath);
                    if (fileName is null) continue;

                    // activity_YYYY-MM-DD.jsonl -> YYYY-MM-DD
                    var date = fileName.Replace("activity_", "").Replace(".jsonl", "");

                    // Baca baris langsung dari berkas JSONL
                    var lines = ReadLinesFromJsonl(jsonlPath);
                    if (lines.Count > 0)
                    {
                        InsertLinesBulk(clientId, lines);
                    }
                }
            }
        }
    }

    private List<ActivityLine> ReadLinesFromJsonl(string path)
    {
        var result = new List<ActivityLine>();
        var jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            // H-S2: tolak nilai integer (mis. "state":99) saat deserialize —
            // pola yang sama seperti IngestEndpoint (T1). Tanpa ini, state
            // tak dikenal lolos lalu meledak di StateToString saat insert.
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) }
        };

        var lines = File.ReadAllLines(path);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var activityLine = JsonSerializer.Deserialize<ActivityLine>(line, jsonOptions);
                if (activityLine is null)
                {
                    _logger.LogWarning("Baris JSONL dilewati di {Path}:{LineNumber}: hasil deserialize null", path, i + 1);
                    continue;
                }
                if (!IsValidRebuildLine(activityLine, out var reason))
                {
                    _logger.LogWarning("Baris JSONL dilewati di {Path}:{LineNumber}: {Reason}", path, i + 1, reason);
                    continue;
                }
                result.Add(activityLine);
            }
            catch (JsonException ex)
            {
                // H-S2: baris rusak dilewati + dicatat, bukan menggagalkan rebuild.
                _logger.LogWarning(ex, "Baris JSONL dilewati di {Path}:{LineNumber}: JSON tidak valid", path, i + 1);
            }
        }
        return result;
    }

    /// <summary>
    /// Validasi baris rebuild sebelum insert. State tak dikenal tidak boleh
    /// mencapai StateToString (di sana ia melempar dan me-rollback seluruh
    /// file); app/title null lolos deserialize (required hanya anotasi)
    /// lalu kena NOT NULL di SQLite. Baris yang gagal di sini dilewati,
    /// bukan menggagalkan rebuild.
    /// </summary>
    private static bool IsValidRebuildLine(ActivityLine line, out string reason)
    {
        if (!Enum.IsDefined(line.State))
        {
            reason = $"state tak dikenal: {(int)line.State}";
            return false;
        }
        if (line.App is null)
        {
            reason = "app null";
            return false;
        }
        if (line.Title is null)
        {
            reason = "title null";
            return false;
        }
        reason = string.Empty;
        return true;
    }

    public void InsertLinesBulk(string clientId, IEnumerable<ActivityLine> lines)
    {
        // Seluruh transaksi dalam satu kunci: tidak ada baca/tulis lain yang
        // boleh menyela di tengah bulk insert.
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            try
            {
                foreach (var line in lines)
                {
                    // H-S2: satu baris beracun tidak boleh me-rollback
                    // seluruh file — lewati + catat, baris baik tetap masuk.
                    if (!IsValidRebuildLine(line, out var reason))
                    {
                        _logger.LogWarning("Baris bulk dilewati untuk client {ClientId}: {Reason}", clientId, reason);
                        continue;
                    }
                    InsertLineInTransaction(transaction, clientId, line);
                }
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }
    }

    private void InsertLineInTransaction(SqliteTransaction transaction, string clientId, ActivityLine line)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = @"
            INSERT OR IGNORE INTO activity_lines (client_id, start, end, dur, state, app, title, tag)
            VALUES (@client_id, @start, @end, @dur, @state, @app, @title, NULL)";
        cmd.Parameters.AddWithValue("@client_id", clientId);
        cmd.Parameters.AddWithValue("@start", line.Start.ToString("O"));
        cmd.Parameters.AddWithValue("@end", line.End.ToString("O"));
        cmd.Parameters.AddWithValue("@dur", line.Dur);
        cmd.Parameters.AddWithValue("@state", StateToString(line.State));
        cmd.Parameters.AddWithValue("@app", line.App);
        cmd.Parameters.AddWithValue("@title", line.Title);
        cmd.ExecuteNonQuery();
    }

    internal static string StateToString(ComputerState state) => state switch
    {
        ComputerState.BootLoginScreen => "boot_login_screen",
        ComputerState.DesktopIdle => "desktop_idle",
        ComputerState.ActiveApp => "active_app",
        ComputerState.Locked => "locked",
        ComputerState.SleepHibernate => "sleep_hibernate",
        ComputerState.Shutdown => "shutdown",
        _ => throw new ArgumentException($"Unknown state: {state}")
    };

    private static ComputerState ParseState(string stateStr)
    {
        return stateStr switch
        {
            "boot_login_screen" => ComputerState.BootLoginScreen,
            "desktop_idle" => ComputerState.DesktopIdle,
            "active_app" => ComputerState.ActiveApp,
            "locked" => ComputerState.Locked,
            "sleep_hibernate" => ComputerState.SleepHibernate,
            "shutdown" => ComputerState.Shutdown,
            _ => throw new ArgumentException($"State tidak dikenal: {stateStr}")
        };
    }

    /// <summary>
    /// Override interval live (ms) untuk client ini; null bila belum pernah diatur.
    /// Kunci "*" adalah default global. Tabel ini TIDAK pernah dibersihkan
    /// RebuildFromJsonl — interval bertahan lewat restart container.
    /// </summary>
    public int? GetLiveIntervalMs(string clientId)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT live_interval_ms FROM live_config WHERE client_id = @client_id";
            cmd.Parameters.AddWithValue("@client_id", clientId);
            var result = cmd.ExecuteScalar();
            return result is null ? null : Convert.ToInt32(result);
        }
    }

    public void SetLiveIntervalMs(string clientId, int liveIntervalMs)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                    INSERT INTO live_config (client_id, live_interval_ms) VALUES (@client_id, @ms)
                    ON CONFLICT(client_id) DO UPDATE SET live_interval_ms = @ms";
            cmd.Parameters.AddWithValue("@client_id", clientId);
            cmd.Parameters.AddWithValue("@ms", liveIntervalMs);
            cmd.ExecuteNonQuery();
        }
    }

    // ================= Versi agent per client =================
    // Dilaporkan client lewat POST /live (agent_version opsional).
    // Disimpan di SQLite (bukan hanya memori) supaya versi tetap tampil
    // setelah restart server. Tabel TIDAK pernah dibersihkan RebuildFromJsonl.

    /// <summary>
    /// Simpan/ubah versi agent (upsert). Pemanggil menjamin agentVersion
    /// sudah bersih (LiveEndpoints.SanitizeAgentVersion): tidak kosong,
    /// maksimal 32 karakter, karakter aman.
    /// </summary>
    public void SetAgentVersion(string clientId, string agentVersion, DateTimeOffset updatedAt)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO client_agent_versions (client_id, agent_version, updated_at)
                VALUES (@client_id, @agent_version, @updated_at)
                ON CONFLICT(client_id) DO UPDATE SET
                    agent_version = @agent_version,
                    updated_at = @updated_at";
            cmd.Parameters.AddWithValue("@client_id", clientId);
            cmd.Parameters.AddWithValue("@agent_version", agentVersion);
            cmd.Parameters.AddWithValue("@updated_at", updatedAt.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Versi agent tersimpan + kapan dilaporkan; null bila belum pernah ada.</summary>
    public (string Version, string UpdatedAt)? GetAgentVersion(string clientId)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT agent_version, updated_at FROM client_agent_versions WHERE client_id = @client_id";
            cmd.Parameters.AddWithValue("@client_id", clientId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            return (reader.GetString(0), reader.GetString(1));
        }
    }

    /// <summary>Semua versi agent tersimpan (client_id -> versi + updated_at), satu query.</summary>
    public Dictionary<string, (string Version, string UpdatedAt)> GetAgentVersions()
    {
        var result = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT client_id, agent_version, updated_at FROM client_agent_versions";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result[reader.GetString(0)] = (reader.GetString(1), reader.GetString(2));
            }
        }
        return result;
    }

    // ================= Selisih jam per client =================
    // Dilaporkan client lewat POST /live (field clock_* opsional).
    // Disimpan di SQLite (bukan hanya memori) supaya offset terakhir tetap
    // tampil setelah restart server. Tabel TIDAK pernah dibersihkan
    // RebuildFromJsonl. Pola sama seperti client_agent_versions.

    /// <summary>Simpan/ubah offset jam terakhir client (upsert).</summary>
    public void SetClockOffset(ClockOffset offset)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO client_clock_offsets (client_id, offset_seconds, client_time, server_time, threshold_seconds, exceeds_threshold, sync_status, updated_at)
                VALUES (@client_id, @offset_seconds, @client_time, @server_time, @threshold_seconds, @exceeds_threshold, @sync_status, @updated_at)
                ON CONFLICT(client_id) DO UPDATE SET
                    offset_seconds = @offset_seconds,
                    client_time = @client_time,
                    server_time = @server_time,
                    threshold_seconds = @threshold_seconds,
                    exceeds_threshold = @exceeds_threshold,
                    sync_status = @sync_status,
                    updated_at = @updated_at";
            cmd.Parameters.AddWithValue("@client_id", offset.ClientId);
            cmd.Parameters.AddWithValue("@offset_seconds", offset.OffsetSeconds);
            cmd.Parameters.AddWithValue("@client_time", offset.ClientTime.ToString("O"));
            cmd.Parameters.AddWithValue("@server_time", offset.ServerTime.ToString("O"));
            cmd.Parameters.AddWithValue("@threshold_seconds", offset.ThresholdSeconds);
            cmd.Parameters.AddWithValue("@exceeds_threshold", offset.ExceedsThreshold ? 1 : 0);
            cmd.Parameters.AddWithValue("@sync_status", offset.SyncStatus);
            cmd.Parameters.AddWithValue("@updated_at", offset.UpdatedAt.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Offset jam tersimpan satu client; null bila belum pernah ada.</summary>
    public ClockOffset? GetClockOffset(string clientId)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT offset_seconds, client_time, server_time, threshold_seconds, exceeds_threshold, sync_status, updated_at FROM client_clock_offsets WHERE client_id = @client_id";
            cmd.Parameters.AddWithValue("@client_id", clientId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            return ReadClockOffset(clientId, reader);
        }
    }

    /// <summary>Semua offset jam tersimpan (client_id -> ClockOffset), satu query.</summary>
    public Dictionary<string, ClockOffset> GetClockOffsets()
    {
        var result = new Dictionary<string, ClockOffset>(StringComparer.Ordinal);
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT client_id, offset_seconds, client_time, server_time, threshold_seconds, exceeds_threshold, sync_status, updated_at FROM client_clock_offsets";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var clientId = reader.GetString(0);
                result[clientId] = ReadClockOffset(clientId, reader, offset: 1);
            }
        }
        return result;
    }

    private static ClockOffset ReadClockOffset(string clientId, SqliteDataReader reader, int offset = 0) =>
        new()
        {
            ClientId = clientId,
            OffsetSeconds = reader.GetDouble(offset),
            ClientTime = DateTimeOffset.Parse(reader.GetString(offset + 1)),
            ServerTime = DateTimeOffset.Parse(reader.GetString(offset + 2)),
            ThresholdSeconds = reader.GetInt32(offset + 3),
            ExceedsThreshold = reader.GetInt32(offset + 4) != 0,
            SyncStatus = reader.GetString(offset + 5),
            UpdatedAt = DateTimeOffset.Parse(reader.GetString(offset + 6)),
        };

    // ================= Nama tampilan client (alias) =================
    // SEMUA metode di sini mengunci _gate seperti metode lain di kelas ini.
    // Alias HANYA nama tampilan di dashboard — hostname asli di
    // discovered_clients tidak pernah diubah, dan client_id tetap GUID yang
    // sama. Tabel ini TIDAK pernah dibersihkan oleh RebuildFromJsonl.

    /// <summary>Alias satu client; null bila belum pernah diatur.</summary>
    public string? GetDisplayName(string clientId)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT display_name FROM client_display_names WHERE client_id = @client_id";
            cmd.Parameters.AddWithValue("@client_id", clientId);
            var result = cmd.ExecuteScalar();
            return result is null ? null : Convert.ToString(result);
        }
    }

    /// <summary>Semua alias (client_id -> display_name), satu query.</summary>
    public Dictionary<string, string> GetDisplayNames()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT client_id, display_name FROM client_display_names";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result[reader.GetString(0)] = reader.GetString(1);
            }
        }
        return result;
    }

    /// <summary>
    /// Simpan/ubah alias (upsert). Pemanggil menjamin display_name sudah
    /// di-trim, tidak kosong, dan maksimal 64 karakter (RenameEndpoints).
    /// </summary>
    public void SetDisplayName(string clientId, string displayName)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO client_display_names (client_id, display_name, updated_at)
                VALUES (@client_id, @display_name, @now)
                ON CONFLICT(client_id) DO UPDATE SET
                    display_name = excluded.display_name, updated_at = excluded.updated_at";
            cmd.Parameters.AddWithValue("@client_id", clientId);
            cmd.Parameters.AddWithValue("@display_name", displayName);
            cmd.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Hapus alias (kembali ke hostname). True bila ada baris yang terhapus.</summary>
    public bool DeleteDisplayName(string clientId)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM client_display_names WHERE client_id = @client_id";
            cmd.Parameters.AddWithValue("@client_id", clientId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    // ================= Hapus satu PC (DELETE /admin/clients/delete) =================
    // Semua tabel yang terkait satu client, kecuali audit_log, app_rules,
    // productivity_settings, dan admin_accounts (tidak boleh disentuh).

    /// <summary>Hapus semua baris activity_lines untuk satu client. Mengembalikan jumlah baris terhapus.</summary>
    public int DeleteClientActivityLines(string clientId)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM activity_lines WHERE client_id = @client_id";
            cmd.Parameters.AddWithValue("@client_id", clientId);
            return cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Hapus entri client_last_seen untuk satu client. True bila ada baris terhapus.</summary>
    public bool DeleteClientLastSeen(string clientId)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM client_last_seen WHERE client_id = @client_id";
            cmd.Parameters.AddWithValue("@client_id", clientId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Hapus entri discovered_clients untuk satu client. True bila ada baris terhapus.</summary>
    public bool DeleteDiscoveredClient(string clientId)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM discovered_clients WHERE client_id = @client_id";
            cmd.Parameters.AddWithValue("@client_id", clientId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Hapus entri live_config untuk satu client. True bila ada baris terhapus.</summary>
    public bool DeleteLiveConfig(string clientId)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM live_config WHERE client_id = @client_id";
            cmd.Parameters.AddWithValue("@client_id", clientId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Hapus entri client_agent_versions untuk satu client. True bila ada baris terhapus.</summary>
    public bool DeleteAgentVersion(string clientId)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM client_agent_versions WHERE client_id = @client_id";
            cmd.Parameters.AddWithValue("@client_id", clientId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>
    /// Apakah client ini dikenal server: ada di discovered_clients (pernah
    /// terlihat di LAN) ATAU di client_last_seen (pernah upload). Dipakai
    /// RenameEndpoints untuk 404 — client yang tidak ada di keduanya tidak
    /// bisa diberi alias.
    /// </summary>
    public bool ClientExists(string clientId)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                SELECT 1 FROM discovered_clients WHERE client_id = @client_id
                UNION ALL
                SELECT 1 FROM client_last_seen WHERE client_id = @client_id
                LIMIT 1";
            cmd.Parameters.AddWithValue("@client_id", clientId);
            return cmd.ExecuteScalar() is not null;
        }
    }

    /// <summary>Hostname asli dari discovery; null bila client belum pernah terdeteksi di LAN.</summary>
    public string? GetDiscoveredHostname(string clientId)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT hostname FROM discovered_clients WHERE client_id = @client_id";
            cmd.Parameters.AddWithValue("@client_id", clientId);
            var result = cmd.ExecuteScalar();
            return result is null ? null : Convert.ToString(result);
        }
    }

    // ================= Aturan produktivitas (app_rules) =================
    // SEMUA metode di sini mengunci _gate seperti metode lain di kelas ini
    // (satu SqliteConnection dipakai bersama; lihat komentar _gate di atas).
    // Tabel app_rules / productivity_settings TIDAK pernah dibersihkan oleh
    // RebuildFromJsonl — aturan bertahan lewat restart container, seperti
    // live_config.

    /// <summary>
    /// Seed default (DESAIN 3.2 + judul SIPD) SEKALI, saat database pertama
    /// kali dipakai. Dijaga flag settings 'seeded': admin yang menghapus
    /// SEMUA aturan dengan sengaja tidak akan di-seed ulang.
    /// </summary>
    public void EnsureProductivitySeeded()
    {
        lock (_gate)
        {
            using var check = _connection.CreateCommand();
            check.CommandText = "SELECT value FROM productivity_settings WHERE key = 'seeded'";
            if (check.ExecuteScalar() is not null) return;

            using var transaction = _connection.BeginTransaction();
            try
            {
                var now = DateTimeOffset.UtcNow.ToString("O");
                foreach (var (kind, pattern, category) in ProductivitySeed.Rules)
                {
                    using var cmd = _connection.CreateCommand();
                    cmd.Transaction = transaction;
                    cmd.CommandText = @"
                        INSERT OR IGNORE INTO app_rules (kind, pattern, category, source, updated_at)
                        VALUES (@kind, @pattern, @category, 'seed', @now)";
                    cmd.Parameters.AddWithValue("@kind", kind);
                    cmd.Parameters.AddWithValue("@pattern", pattern);
                    cmd.Parameters.AddWithValue("@category", category);
                    cmd.Parameters.AddWithValue("@now", now);
                    cmd.ExecuteNonQuery();
                }
                foreach (var (key, value) in ProductivitySeed.Settings)
                {
                    using var cmd = _connection.CreateCommand();
                    cmd.Transaction = transaction;
                    cmd.CommandText = @"
                        INSERT OR IGNORE INTO productivity_settings (key, value) VALUES (@key, @value)";
                    cmd.Parameters.AddWithValue("@key", key);
                    cmd.Parameters.AddWithValue("@value", value);
                    cmd.ExecuteNonQuery();
                }
                using var flag = _connection.CreateCommand();
                flag.Transaction = transaction;
                flag.CommandText = "INSERT INTO productivity_settings (key, value) VALUES ('seeded', '1')";
                flag.ExecuteNonQuery();
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }
    }

    public List<AppRuleRow> GetAppRules()
    {
        var result = new List<AppRuleRow>();
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT kind, pattern, category, source, updated_at FROM app_rules ORDER BY kind, pattern";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add(new AppRuleRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
            }
        }
        return result;
    }

    public Dictionary<string, string> GetProductivitySettings()
    {
        var result = new Dictionary<string, string>();
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT key, value FROM productivity_settings";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result[reader.GetString(0)] = reader.GetString(1);
            }
        }
        return result;
    }

    /// <summary>Normalisasi pola: huruf kecil semua (pencocokan tidak case-sensitive).</summary>
    public static string NormalizeRulePattern(string kind, string pattern)
    {
        return pattern.Trim().ToLowerInvariant();
    }

    public static void ValidateRule(string kind, string category)
    {
        if (!ProductivitySeed.AllowedKinds.Contains(kind))
        {
            throw new ArgumentException($"Jenis pola '{kind}' tidak dikenal. Gunakan: {string.Join(", ", ProductivitySeed.AllowedKinds)}.");
        }
        if (!ProductivitySeed.AllowedCategories.Contains(category))
        {
            throw new ArgumentException($"Kategori '{category}' tidak dikenal. Gunakan: {string.Join(", ", ProductivitySeed.AllowedCategories)}.");
        }
    }

    /// <summary>Tambah atau ubah satu aturan (upsert). source: 'admin' atau 'seed'.</summary>
    public void UpsertAppRule(string kind, string pattern, string category, string source = "admin")
    {
        ValidateRule(kind, category);
        var normalized = NormalizeRulePattern(kind, pattern);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new ArgumentException("Pola aturan tidak boleh kosong.");
        }
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO app_rules (kind, pattern, category, source, updated_at)
                VALUES (@kind, @pattern, @category, @source, @now)
                ON CONFLICT(kind, pattern) DO UPDATE SET
                    category = excluded.category, source = excluded.source, updated_at = excluded.updated_at";
            cmd.Parameters.AddWithValue("@kind", kind);
            cmd.Parameters.AddWithValue("@pattern", normalized);
            cmd.Parameters.AddWithValue("@category", category);
            cmd.Parameters.AddWithValue("@source", source);
            cmd.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Hapus satu aturan. Mengembalikan true bila ada baris yang terhapus.</summary>
    public bool DeleteAppRule(string kind, string pattern)
    {
        var normalized = NormalizeRulePattern(kind, pattern);
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM app_rules WHERE kind = @kind AND pattern = @pattern";
            cmd.Parameters.AddWithValue("@kind", kind);
            cmd.Parameters.AddWithValue("@pattern", normalized);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public void SetProductivitySetting(string key, string value)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO productivity_settings (key, value) VALUES (@key, @value)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value";
            cmd.Parameters.AddWithValue("@key", key);
            cmd.Parameters.AddWithValue("@value", value);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Ambil satu pengaturan produktivitas; null bila kunci belum ada.</summary>
    public string? GetProductivitySetting(string key)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT value FROM productivity_settings WHERE key = @key";
            cmd.Parameters.AddWithValue("@key", key);
            var result = cmd.ExecuteScalar();
            return result?.ToString();
        }
    }

    // ================= Akun admin (M-S4, Fase 2.3/2.9) =================
    // Hash ber-salt PBKDF2 (AdminAccounts.cs). Username disimpan huruf
    // kecil (pencarian case-insensitive di service).

    public AdminAccount? GetAdminAccount(string username)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                SELECT username, password_hash, created_at, updated_at, is_main_admin, first_login
                FROM admin_accounts WHERE username = @username";
            cmd.Parameters.AddWithValue("@username", username);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            return new AdminAccount(
                reader.GetString(0),
                reader.GetString(1),
                DateTimeOffset.Parse(reader.GetString(2)),
                DateTimeOffset.Parse(reader.GetString(3)),
                reader.GetInt64(4) != 0,
                reader.GetInt64(5) != 0);
        }
    }

    public IReadOnlyList<AdminAccount> ListAdminAccounts()
    {
        lock (_gate)
        {
            var result = new List<AdminAccount>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                SELECT username, password_hash, created_at, updated_at, is_main_admin, first_login
                FROM admin_accounts ORDER BY username";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add(new AdminAccount(
                    reader.GetString(0),
                    reader.GetString(1),
                    DateTimeOffset.Parse(reader.GetString(2)),
                    DateTimeOffset.Parse(reader.GetString(3)),
                    reader.GetInt64(4) != 0,
                    reader.GetInt64(5) != 0));
            }

            return result;
        }
    }

    public void UpsertAdminAccount(AdminAccount account)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO admin_accounts (username, password_hash, created_at, updated_at, is_main_admin, first_login)
                VALUES (@username, @hash, @created, @updated, @main, @first)
                ON CONFLICT(username) DO UPDATE SET
                    password_hash = excluded.password_hash,
                    updated_at = excluded.updated_at,
                    is_main_admin = excluded.is_main_admin,
                    first_login = excluded.first_login";
            cmd.Parameters.AddWithValue("@username", account.Username);
            cmd.Parameters.AddWithValue("@hash", account.PasswordHash);
            cmd.Parameters.AddWithValue("@created", account.CreatedAt.ToString("O"));
            cmd.Parameters.AddWithValue("@updated", account.UpdatedAt.ToString("O"));
            cmd.Parameters.AddWithValue("@main", account.IsMainAdmin ? 1 : 0);
            cmd.Parameters.AddWithValue("@first", account.FirstLogin ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Jadikan satu akun sebagai Admin utama (dan cabut flag dari semua
    /// akun lain) — atomik dalam satu transaksi. False bila akun tidak ada
    /// (tidak ada yang diubah).
    /// </summary>
    public bool SetMainAdmin(string username)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            using (var clear = _connection.CreateCommand())
            {
                clear.Transaction = transaction;
                clear.CommandText = "UPDATE admin_accounts SET is_main_admin = 0";
                clear.ExecuteNonQuery();
            }

            int affected;
            using (var set = _connection.CreateCommand())
            {
                set.Transaction = transaction;
                set.CommandText = "UPDATE admin_accounts SET is_main_admin = 1 WHERE username = @username";
                set.Parameters.AddWithValue("@username", username);
                affected = set.ExecuteNonQuery();
            }

            if (affected == 0)
            {
                transaction.Rollback();
                return false;
            }

            transaction.Commit();
            return true;
        }
    }

    /// <summary>Akun dengan is_main_admin=1, atau null bila belum ada.</summary>
    public AdminAccount? GetMainAdmin()
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                SELECT username, password_hash, created_at, updated_at, is_main_admin, first_login
                FROM admin_accounts WHERE is_main_admin = 1 LIMIT 1";
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            return new AdminAccount(
                reader.GetString(0),
                reader.GetString(1),
                DateTimeOffset.Parse(reader.GetString(2)),
                DateTimeOffset.Parse(reader.GetString(3)),
                reader.GetInt64(4) != 0,
                reader.GetInt64(5) != 0);
        }
    }

    /// <summary>Hapus akun admin. True bila ada baris yang dihapus.</summary>
    public bool DeleteAdminAccount(string username)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM admin_accounts WHERE username = @username";
            cmd.Parameters.AddWithValue("@username", username);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>
    /// Ganti username akun admin (rename). Satu UPDATE — atomik; flag
    /// is_main_admin / first_login, hash, dan created_at ikut baris yang
    /// sama, jadi penanda Admin utama pindah otomatis bersama nama.
    /// True bila ada baris yang diubah. TIDAK ada FK ke
    /// admin_accounts.username di skema ini (audit menyimpan teks bebas),
    /// jadi tidak ada referensi lain yang perlu di-cascade.
    /// </summary>
    public bool RenameAdminAccount(string oldUsername, string newUsername)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "UPDATE admin_accounts SET username = @new, updated_at = @updated WHERE username = @old";
            cmd.Parameters.AddWithValue("@new", newUsername);
            cmd.Parameters.AddWithValue("@updated", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("@old", oldUsername);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    // ================= Catatan perubahan (audit log Settings) =================

    /// <summary>Tambah satu entri audit (aktor + teks perubahan, bahasa umum).</summary>
    public void AddAuditEntry(string actor, string action)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO audit_log (actor, action, created_at)
                VALUES (@actor, @action, @created)";
            // Batas ukuran baris audit: pemanggil tidak boleh mengisi
            // disk lewat actor/action raksasa.
            cmd.Parameters.AddWithValue("@actor", actor.Length > 128 ? actor[..128] : actor);
            cmd.Parameters.AddWithValue("@action", action.Length > 512 ? action[..512] : action);
            cmd.Parameters.AddWithValue("@created", DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Entri audit terbaru dulu (default 100).</summary>
    public List<AuditEntry> ListAuditEntries(int limit = 100)
    {
        var result = new List<AuditEntry>();
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                SELECT id, actor, action, created_at FROM audit_log
                ORDER BY id DESC LIMIT @limit";
            cmd.Parameters.AddWithValue("@limit", limit);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add(new AuditEntry(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    DateTimeOffset.Parse(reader.GetString(3))));
            }
        }
        return result;
    }

    /// <summary>
    /// Ganti SEMUA aturan + pengaturan yang diberikan dengan yang baru
    /// (dipakai POST /rules action=replace). Daftar aturan yang tidak
    /// disertakan dianggap dihapus — pemanggil mengirim dokumen lengkap.
    /// </summary>
    public void ReplaceProductivityRules(IEnumerable<AppRuleRow> rules, IEnumerable<KeyValuePair<string, string>> settings)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            try
            {
                using var del = _connection.CreateCommand();
                del.Transaction = transaction;
                del.CommandText = "DELETE FROM app_rules";
                del.ExecuteNonQuery();

                foreach (var rule in rules)
                {
                    ValidateRule(rule.Kind, rule.Category);
                    var normalized = NormalizeRulePattern(rule.Kind, rule.Pattern);
                    if (string.IsNullOrWhiteSpace(normalized)) continue;
                    using var cmd = _connection.CreateCommand();
                    cmd.Transaction = transaction;
                    cmd.CommandText = @"
                        INSERT INTO app_rules (kind, pattern, category, source, updated_at)
                        VALUES (@kind, @pattern, @category, @source, @now)";
                    cmd.Parameters.AddWithValue("@kind", rule.Kind);
                    cmd.Parameters.AddWithValue("@pattern", normalized);
                    cmd.Parameters.AddWithValue("@category", rule.Category);
                    cmd.Parameters.AddWithValue("@source", rule.Source);
                    cmd.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToString("O"));
                    cmd.ExecuteNonQuery();
                }
                foreach (var (key, value) in settings)
                {
                    using var cmd = _connection.CreateCommand();
                    cmd.Transaction = transaction;
                    cmd.CommandText = @"
                        INSERT INTO productivity_settings (key, value) VALUES (@key, @value)
                        ON CONFLICT(key) DO UPDATE SET value = excluded.value";
                    cmd.Parameters.AddWithValue("@key", key);
                    cmd.Parameters.AddWithValue("@value", value);
                    cmd.ExecuteNonQuery();
                }
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }
    }

    // ================= Inventaris aplikasi =================
    // Dibangun dari activity_lines yang SUDAH mengalir — tanpa perubahan
    // client, tanpa scan registry. Scan "installed programs" di client
    // adalah fitur mendatang (lihat laporan), bukan ronde ini.

    private List<InventoryApp> InventoryFromReader(SqliteDataReader reader, bool withClientCount)
    {
        var result = new List<InventoryApp>();
        while (reader.Read())
        {
            var app = reader.GetString(0);
            var intervals = reader.GetInt32(1);
            var totalSeconds = reader.GetInt64(2);
            var lastSeen = reader.GetString(3);
            var clientCount = withClientCount ? reader.GetInt32(4) : 1;
            result.Add(new InventoryApp(app, intervals, totalSeconds, lastSeen, Array.Empty<string>(), clientCount));
        }
        return result;
    }

    private void FillSampleTitles(List<InventoryApp> apps, string? clientId)
    {
        // Contoh judul: 3 judul berbeda yang terakhir terlihat per aplikasi.
        // Query terpisah per aplikasi supaya GROUP_CONCAT tidak membengkak
        // untuk aplikasi dengan ribuan judul berbeda (mis. chrome.exe).
        for (var i = 0; i < apps.Count; i++)
        {
            var titles = new List<string>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                SELECT DISTINCT title FROM activity_lines
                WHERE app = @app AND (@client_id IS NULL OR client_id = @client_id)
                  AND title <> ''
                ORDER BY end DESC LIMIT 3";
            cmd.Parameters.AddWithValue("@app", apps[i].App);
            cmd.Parameters.AddWithValue("@client_id", (object?)clientId ?? DBNull.Value);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) titles.Add(reader.GetString(0));
            apps[i] = apps[i] with { SampleTitles = titles.ToArray() };
        }
    }

    /// <summary>Inventaris gabungan semua client: distinct app + jumlah interval + terakhir terlihat.</summary>
    public List<InventoryApp> GetInventoryAll()
    {
        List<InventoryApp> result;
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                SELECT app, COUNT(*) AS n, COALESCE(SUM(dur), 0) AS secs, MAX(end) AS last_seen,
                       COUNT(DISTINCT client_id) AS clients
                FROM activity_lines GROUP BY app ORDER BY n DESC";
            using var reader = cmd.ExecuteReader();
            result = InventoryFromReader(reader, withClientCount: true);
            FillSampleTitles(result, clientId: null);
        }
        return result;
    }

    /// <summary>Inventaris per client (client tanpa data tidak muncul).</summary>
    public List<InventoryClient> GetInventoryByClient()
    {
        var byClient = new Dictionary<string, List<InventoryApp>>();
        var order = new List<string>();
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                SELECT client_id, app, COUNT(*) AS n, COALESCE(SUM(dur), 0) AS secs, MAX(end) AS last_seen
                FROM activity_lines GROUP BY client_id, app ORDER BY client_id, n DESC";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var clientId = reader.GetString(0);
                var app = new InventoryApp(reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetString(4), Array.Empty<string>(), 1);
                if (!byClient.TryGetValue(clientId, out var list))
                {
                    list = new List<InventoryApp>();
                    byClient[clientId] = list;
                    order.Add(clientId);
                }
                list.Add(app);
            }
            foreach (var clientId in order) FillSampleTitles(byClient[clientId], clientId);
        }
        var hostnames = GetDiscoveredClients().ToDictionary(r => r.ClientId, r => r.Hostname);
        return order.Select(cid => new InventoryClient(cid, hostnames.TryGetValue(cid, out var h) ? h : cid, byClient[cid])).ToList();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _connection.Dispose();
        }
    }
}
