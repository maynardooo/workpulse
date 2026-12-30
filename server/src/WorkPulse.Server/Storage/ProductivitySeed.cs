namespace WorkPulse.Server.Storage;

/// <summary>
/// Aturan default produktivitas (DESAIN 3.2) + aturan judul SIPD.
/// Di-seed SEKALI ke SQLite (tabel app_rules + productivity_settings) saat
/// database pertama kali dipakai dengan tabel kosong; sesudah itu admin
/// mengubahnya lewat UI (POST /rules), BUKAN lewat file.
/// Pola disimpan huruf kecil semua (pencocokan di category.js tidak
/// membedakan huruf besar/kecil). Kategori yang diizinkan:
/// kerja | rapat | media | pelatihan | non-kerja | netral.
/// "belum-dikategorikan" BUKAN kategori yang disimpan — itu fallback bila
/// tidak ada aturan yang cocok (memilihnya di UI berarti HAPUS aturan).
/// </summary>
public static class ProductivitySeed
{
    public const string Version = "v1";
    public const string EffectiveDate = "2026-12-25";

    /// <summary>(kind, pattern, category). kind: app | domain | title.</summary>
    public static readonly IReadOnlyList<(string Kind, string Pattern, string Category)> Rules =
        new List<(string, string, string)>
        {
            // --- Aplikasi kerja (exe) ---
    // notepad.exe SENGAJA TIDAK ADA di sini (mengesampingkan DESAIN 3.2
    // yang menaruhnya di Produktif
    // dengan peringatan "terlalu umum"): Notepad BUKAN Produktif. Ia dibiarkan
    // "Belum dikategorikan" (bukan Netral) — konsisten dengan harness
    // (snapshot "*Uji - Notepad" harus BUKAN "Bekerja").
            ("app", "winword.exe", "kerja"),
            ("app", "excel.exe", "kerja"),
            ("app", "powerpnt.exe", "kerja"),
            ("app", "outlook.exe", "kerja"),
            ("app", "code.exe", "kerja"),          // VS Code
            ("app", "ms-teams.exe", "kerja"),      // Teams sebagai chat kerja; rapat ditentukan flag, bukan nama app
            ("app", "acrobat.exe", "kerja"),       // Adobe Acrobat — baca PDF kerja
            ("app", "acrord32.exe", "kerja"),      // Adobe Acrobat Reader
            // --- Aplikasi netral ---
            ("app", "explorer.exe", "netral"),     // Program Manager / desktop
            ("app", "applicationframehost.exe", "netral"), // Settings (UWP host)
            ("app", "calculatorapp.exe", "netral"),// Kalkulator (UWP)
            ("app", "calc.exe", "netral"),         // Kalkulator (klasik)
            ("app", "taskmgr.exe", "netral"),      // Task Manager
            ("app", "snippingtool.exe", "netral"), // Snipping Tool
            // --- Domain kerja (butuh URL tab dari ekstensi browser) ---
            ("domain", "sipd.kemendagri.go.id", "kerja"),
            ("domain", "docs.google.com", "kerja"),
            ("domain", "sheets.google.com", "kerja"),
            ("domain", "slides.google.com", "kerja"),
            ("domain", "drive.google.com", "kerja"),
            ("domain", "mail.google.com", "kerja"), // Gmail kantor
            // --- Domain non-kerja ---
            ("domain", "facebook.com", "non-kerja"),
            ("domain", "instagram.com", "non-kerja"),
            ("domain", "x.com", "non-kerja"),
            ("domain", "twitter.com", "non-kerja"),
            ("domain", "tiktok.com", "non-kerja"),
            ("domain", "tokopedia.com", "non-kerja"),
            ("domain", "shopee.co.id", "non-kerja"),
            ("domain", "youtube.com", "non-kerja"), // Di luar whitelist; bila flag media menyala -> Media
            ("domain", "netflix.com", "non-kerja"),
            ("domain", "spotify.com", "non-kerja"),
            // --- Judul tab (HANYA pola judul khas — bukan jalan umum) ---
            // FALLBACK SIPD: domain SIPD butuh
            // ekstensi browser (belum ada), tapi judul tab SIPD khas dan
            // sudah tercatat di JSONL ("Sistem Informasi Pemerintahan
            // Daerah - Penatausahaan"). Tanpa URL pun tab SIPD terhitung Produktif.
            ("title", "sistem informasi pemerintahan daerah", "kerja"),
            // Judul tab berakhiran "- YouTube" (contoh nyata Dell 25 Des 2026).
            ("title", "youtube", "non-kerja"),
        };

    public static readonly IReadOnlyDictionary<string, string> Settings =
        new Dictionary<string, string>
        {
            ["version"] = Version,
            ["effectiveDate"] = EffectiveDate,
            ["workHoursStart"] = "08:00",
            ["workHoursEnd"] = "17:00",
            ["breakStart"] = "12:00",
            ["breakEnd"] = "13:00",
            ["workMinutesPerDay"] = "480",
            ["meetingCountsAsWork"] = "true",
            ["mediaCountsAsWork"] = "false",
            ["unknownBrowserTabCategory"] = "belum-dikategorikan",
            // Whitelist pelatihan KOSONG (JSON array) — belum ada video yang
            // dihitung Pelatihan; model whitelist masih menunggu keputusan.
            ["trainingWhitelistUrls"] = "[]",
            ["trainingWhitelistChannels"] = "[]",
            ["trainingWhitelistDomains"] = "[]",
        };

    /// <summary>Aplikasi media (dipakai hanya bila flag media menyala).</summary>
    public static readonly IReadOnlyList<string> MediaApps =
        new List<string>
        {
            "chrome.exe", "msedge.exe", "firefox.exe", "brave.exe", "opera.exe",
            "vlc.exe", "wmplayer.exe", "spotify.exe",
        };

    public static readonly IReadOnlyDictionary<string, string> CategoryLabels =
        new Dictionary<string, string>
        {
            ["kerja"] = "Produktif",
            ["rapat"] = "Rapat",
            ["pelatihan"] = "Pelatihan",
            ["media"] = "Media",
            ["non-kerja"] = "Tidak produktif",
            ["netral"] = "Netral",
            ["belum-dikategorikan"] = "Belum dikategorikan",
            ["idle"] = "Idle",
            ["terkunci"] = "Terkunci",
            ["tidur"] = "Tidur",
            ["boot"] = "Boot/Login",
            ["shutdown"] = "Shutdown",
        };

    public static readonly IReadOnlyList<string> AllowedKinds = new List<string> { "app", "domain", "title" };

    public static readonly IReadOnlyList<string> AllowedCategories =
        new List<string> { "kerja", "rapat", "media", "pelatihan", "non-kerja", "netral" };
}
