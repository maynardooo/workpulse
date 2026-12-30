using System.Text.Json;

namespace WorkPulse.Core.Privacy;

/// <summary>
/// Satu aturan pengecualian privasi (Fase 5.1):
/// aplikasi/situs yang TIDAK dicatat sama sekali.
///
/// - Kind "process": cocok bila nama proses sama persis setelah normalisasi
///   (buang akhiran ".exe", case-insensitive).
/// - Kind "title": cocok bila judul mengandung kata/frasa setelah normalisasi
///   (lowercase, non-alfanumerik → spasi, pad spasi) — pola "BRI" TIDAK cocok
///   dengan judul "Bridge", tapi cocok dengan token "BRI".
///
/// Format JSON: {"rules":[{"kind":"process","pattern":"WhatsApp.exe"}]}.
/// Cermin server: <c>WorkPulse.Server.Services.ExclusionMatcher</c> meniru
/// semantik ini (duplikasi kecil yang disengaja — fungsi murni); vektor tes
/// yang sama dipakai di kedua suite
/// (<c>ExclusionFilterTests</c> dan <c>ExclusionMatcherTests</c>).
/// </summary>
public sealed record ExclusionRule(string Kind, string Pattern)
{
    public const string KindProcess = "process";
    public const string KindTitle = "title";
}

/// <summary>
/// Daftar pengecualian yang dipakai <c>StateMachine</c> (client) untuk
/// menahan interval dari aplikasi yang dikecualikan.
///
/// Thread-safe: <c>StateMachine</c> membaca (tiap event Agent) sementara
/// <c>LiveStateReporter</c> memperbarui daftar (tiap refresh config 30 detik)
/// — daftar disimpan sebagai referensi yang diganti atomik di bawah lock.
/// </summary>
public sealed class ExclusionFilter
{
    private readonly object _gate = new();
    private IReadOnlyList<ExclusionRule> _rules;

    /// <summary>Daftar default terkompilasi (seed Fase 5.1) — dipakai client
    /// bila server belum pernah mengirim daftar (mis. server tidak terjangkau).</summary>
    public static IReadOnlyList<ExclusionRule> DefaultRules { get; } = new[]
    {
        // Pesan pribadi (process).
        new ExclusionRule(ExclusionRule.KindProcess, "WhatsApp.exe"),
        new ExclusionRule(ExclusionRule.KindProcess, "Telegram.exe"),
        new ExclusionRule(ExclusionRule.KindProcess, "Signal.exe"),
        new ExclusionRule(ExclusionRule.KindProcess, "LINE.exe"),
        // Pesan pribadi (web) + perbankan + kesehatan (title).
        new ExclusionRule(ExclusionRule.KindTitle, "WhatsApp Web"),
        new ExclusionRule(ExclusionRule.KindTitle, "Telegram Web"),
        new ExclusionRule(ExclusionRule.KindTitle, "BCA"),
        new ExclusionRule(ExclusionRule.KindTitle, "KlikBCA"),
        new ExclusionRule(ExclusionRule.KindTitle, "myBCA"),
        new ExclusionRule(ExclusionRule.KindTitle, "Bank Mandiri"),
        new ExclusionRule(ExclusionRule.KindTitle, "Livin"),
        new ExclusionRule(ExclusionRule.KindTitle, "BRI"),
        new ExclusionRule(ExclusionRule.KindTitle, "BRImo"),
        new ExclusionRule(ExclusionRule.KindTitle, "BNI"),
        new ExclusionRule(ExclusionRule.KindTitle, "CIMB"),
        new ExclusionRule(ExclusionRule.KindTitle, "Danamon"),
        new ExclusionRule(ExclusionRule.KindTitle, "Permata"),
        new ExclusionRule(ExclusionRule.KindTitle, "Internet Banking"),
        new ExclusionRule(ExclusionRule.KindTitle, "Mobile Banking"),
        new ExclusionRule(ExclusionRule.KindTitle, "BSI"),
        new ExclusionRule(ExclusionRule.KindTitle, "Bank Syariah"),
        new ExclusionRule(ExclusionRule.KindTitle, "OCBC"),
        new ExclusionRule(ExclusionRule.KindTitle, "Maybank"),
        new ExclusionRule(ExclusionRule.KindTitle, "Panin"),
        new ExclusionRule(ExclusionRule.KindTitle, "BTN"),
        new ExclusionRule(ExclusionRule.KindTitle, "Jenius"),
        new ExclusionRule(ExclusionRule.KindTitle, "SeaBank"),
        new ExclusionRule(ExclusionRule.KindTitle, "Blu"),
        new ExclusionRule(ExclusionRule.KindTitle, "Digibank"),
        new ExclusionRule(ExclusionRule.KindTitle, "TMRW"),
        new ExclusionRule(ExclusionRule.KindTitle, "GoPay"),
        new ExclusionRule(ExclusionRule.KindTitle, "OVO"),
        new ExclusionRule(ExclusionRule.KindTitle, "ShopeePay"),
        new ExclusionRule(ExclusionRule.KindTitle, "Halodoc"),
        new ExclusionRule(ExclusionRule.KindTitle, "Alodokter"),
        new ExclusionRule(ExclusionRule.KindTitle, "BPJS Kesehatan"),
        new ExclusionRule(ExclusionRule.KindTitle, "SehatQ"),
        new ExclusionRule(ExclusionRule.KindTitle, "KlikDokter"),
        new ExclusionRule(ExclusionRule.KindTitle, "Good Doctor"),
        // Sengaja TIDAK masuk: DANA (kata umum "dana" terlalu luas) dan
        // Discord (campuran kerja/pribadi — admin bisa menambah).
    };

    /// <summary>Filter baru berisi <see cref="DefaultRules"/>.</summary>
    public ExclusionFilter()
        : this(DefaultRules)
    {
    }

    /// <summary>Filter baru berisi daftar awal; aturan yang tidak valid
    /// (kind bukan process/title, pola kosong setelah normalisasi) dibuang.</summary>
    public ExclusionFilter(IEnumerable<ExclusionRule> rules)
    {
        _rules = NormalizeRules(rules ?? throw new ArgumentNullException(nameof(rules)));
    }

    /// <summary>Salinan daftar saat ini (aman dibaca dari thread mana pun).</summary>
    public IReadOnlyList<ExclusionRule> Rules
    {
        get
        {
            lock (_gate)
            {
                return _rules;
            }
        }
    }

    /// <summary>Ganti seluruh daftar secara atomik; aturan yang tidak valid dibuang.</summary>
    public void SetRules(IEnumerable<ExclusionRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var normalized = NormalizeRules(rules);
        lock (_gate)
        {
            _rules = normalized;
        }
    }

    /// <summary>True bila app atau title cocok dengan salah satu aturan.
    /// <paramref name="title"/> null → hanya aturan process yang berlaku.</summary>
    public bool IsExcluded(string? app, string? title)
    {
        IReadOnlyList<ExclusionRule> rules;
        lock (_gate)
        {
            rules = _rules;
        }

        foreach (var rule in rules)
        {
            if (string.Equals(rule.Kind, ExclusionRule.KindProcess, StringComparison.Ordinal))
            {
                if (MatchesProcess(rule.Pattern, app))
                {
                    return true;
                }
            }
            else if (string.Equals(rule.Kind, ExclusionRule.KindTitle, StringComparison.Ordinal))
            {
                if (MatchesTitle(rule.Pattern, title))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Parse dokumen {"rules":[...]}. False bila JSON tidak valid,
    /// root bukan object, "rules" hilang/bukan array, atau array tak-kosong
    /// tidak menghasilkan satu pun aturan valid (bentuk salah). Entri yang
    /// tidak valid dilewati satu per satu; array kosong adalah daftar kosong
    /// yang sah (tidak ada pengecualian).</summary>
    public static bool TryParseJson(string json, out IReadOnlyList<ExclusionRule>? rules)
    {
        rules = null;
        ExclusionFileDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<ExclusionFileDto>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return false;
        }

        if (dto?.Rules is null)
        {
            return false;
        }

        var parsed = NormalizeRules(dto.Rules.Select(r => new ExclusionRule(r.Kind ?? "", r.Pattern ?? "")));
        if (dto.Rules.Count > 0 && parsed.Count == 0)
        {
            return false;
        }

        rules = parsed;
        return true;
    }

    /// <summary>Serialisasi daftar ke dokumen {"rules":[...]} (format yang
    /// sama dengan yang dibaca <see cref="TryParseJson"/>).</summary>
    public static string ToJson(IReadOnlyList<ExclusionRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return JsonSerializer.Serialize(
            new { rules = rules.Select(r => new { kind = r.Kind, pattern = r.Pattern }) },
            JsonOptions);
    }

    /// <summary>Buang aturan yang tidak valid + normalisasi kind ke huruf kecil.</summary>
    internal static IReadOnlyList<ExclusionRule> NormalizeRules(IEnumerable<ExclusionRule> rules)
    {
        var kept = new List<ExclusionRule>();
        foreach (var rule in rules)
        {
            if (rule is null)
            {
                continue;
            }

            string kind;
            if (string.Equals(rule.Kind, ExclusionRule.KindProcess, StringComparison.OrdinalIgnoreCase))
            {
                kind = ExclusionRule.KindProcess;
            }
            else if (string.Equals(rule.Kind, ExclusionRule.KindTitle, StringComparison.OrdinalIgnoreCase))
            {
                kind = ExclusionRule.KindTitle;
            }
            else
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(rule.Pattern))
            {
                continue;
            }

            // Pola yang hilang seluruhnya setelah normalisasi (mis. hanya
            // tanda baca) tidak akan pernah cocok — buang.
            var normalized = kind == ExclusionRule.KindProcess
                ? NormalizeProcessName(rule.Pattern)
                : NormalizeTitle(rule.Pattern);
            if (normalized.Length == 0)
            {
                continue;
            }

            kept.Add(new ExclusionRule(kind, rule.Pattern));
        }

        return kept;
    }

    /// <summary>Process cocok bila sama persis setelah normalisasi (buang
    /// akhiran ".exe", case-insensitive).</summary>
    internal static bool MatchesProcess(string pattern, string? app)
    {
        if (string.IsNullOrWhiteSpace(app))
        {
            return false;
        }

        return string.Equals(
            NormalizeProcessName(pattern),
            NormalizeProcessName(app),
            StringComparison.Ordinal);
    }

    /// <summary>Title cocok bila mengandung kata/frasa setelah normalisasi
    /// (lowercase, non-alfanumerik → spasi, pad spasi) — pencocokan batas kata.</summary>
    internal static bool MatchesTitle(string pattern, string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        var normalizedPattern = NormalizeTitle(pattern);
        if (normalizedPattern.Length == 0)
        {
            return false;
        }

        var paddedTitle = " " + NormalizeTitle(title) + " ";
        var paddedPattern = " " + normalizedPattern + " ";
        return paddedTitle.Contains(paddedPattern, StringComparison.Ordinal);
    }

    /// <summary>Normalisasi nama proses: trim, buang satu akhiran ".exe"
    /// (case-insensitive), lowercase invariant.</summary>
    internal static string NormalizeProcessName(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }

        return trimmed.ToLowerInvariant();
    }

    /// <summary>Normalisasi judul: lowercase, tiap karakter non-alfanumerik
    /// jadi spasi, runtunan spasi diciutkan jadi satu, trim. Tanpa pad —
    /// pad ditambahkan pemanggil (lihat <see cref="MatchesTitle"/>).</summary>
    internal static string NormalizeTitle(string value)
    {
        var chars = new char[value.Length];
        var length = 0;
        var lastWasSpace = true; // awal dianggap spasi supaya trim implisit
        foreach (var c in value.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                chars[length++] = c;
                lastWasSpace = false;
            }
            else if (!lastWasSpace)
            {
                chars[length++] = ' ';
                lastWasSpace = true;
            }
        }

        // Buang spasi akhir bila ada.
        if (length > 0 && chars[length - 1] == ' ')
        {
            length--;
        }

        return new string(chars, 0, length);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private sealed record ExclusionFileDto(List<ExclusionRuleDto>? Rules);

    private sealed record ExclusionRuleDto(string? Kind, string? Pattern);
}
