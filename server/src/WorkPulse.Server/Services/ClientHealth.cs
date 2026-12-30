namespace WorkPulse.Server.Services;

/// <summary>
/// Ambang kesegaran 3 sinyal kesehatan client — SATU-SATUNYA tempat angka
/// ini hidup di server. Dashboard TIDAK boleh punya angka sendiri: ia hanya
/// memakai `status`/`status_reason` dari /clients dan /clients/discovered.
/// Nilai sama dengan yang dulu dipakai dashboard (live 10 dtk,
/// upload/discovery 180 dtk) supaya tidak ada dua definisi "online".
/// </summary>
public static class ClientHealthThresholds
{
    /// <summary>Live basi bila updated_at lebih tua dari ini (detik).</summary>
    public const int LiveStaleSeconds = 10;

    /// <summary>Upload (last_seen di client_last_seen) basi bila lebih tua dari ini (detik).</summary>
    public const int UploadStaleSeconds = 180;

    /// <summary>Discovery (last_seen di discovered_clients) basi bila lebih tua dari ini (detik).</summary>
    public const int DiscoveryStaleSeconds = 180;
}

/// <summary>
/// Tiga sinyal yang SUDAH ADA di server, tanpa ubah client:
/// live (in-memory, LiveStateStore), upload (SQLite client_last_seen),
/// discovery (SQLite discovered_clients).
/// </summary>
public sealed record ClientHealthSignals(
    DateTimeOffset? LiveUpdatedAt,
    DateTimeOffset? UploadLastSeen,
    DateTimeOffset? DiscoveryLastSeen,
    bool Enrolled);

/// <summary>
/// Hasil penilaian kesehatan satu client. `Status` adalah slug stabil untuk
/// kode (`online` | `agent_issue` | `pc_off` | `not_enrolled`);
/// `StatusReason` kalimat singkat Bahasa Indonesia untuk ditampilkan.
/// </summary>
public sealed record ClientHealth(string Status, string StatusReason);

/// <summary>
/// Menilai status kesehatan client dari 3 sinyal yang sudah ada.
/// Murni (tidak membaca DB/store): `now` di-inject supaya tes deterministik.
/// </summary>
public static class ClientHealthEvaluator
{
    /// <summary>Live segar (agent hidup dan melapor).</summary>
    public const string Online = "online";

    /// <summary>PC terlihat di LAN tapi live + upload basi (pelapornya diam).</summary>
    public const string AgentIssue = "agent_issue";

    /// <summary>Ketiga sinyal basi: PC mati/tidur (atau tak terjangkau).</summary>
    public const string PcOff = "pc_off";

    /// <summary>Ada di discovery tapi belum terdaftar (tidak ada token).</summary>
    public const string NotEnrolled = "not_enrolled";

    public static ClientHealth Evaluate(ClientHealthSignals signals, DateTimeOffset now)
    {
        var liveAge = Age(signals.LiveUpdatedAt, now);
        var uploadAge = Age(signals.UploadLastSeen, now);
        var discoveryAge = Age(signals.DiscoveryLastSeen, now);

        // Live segar = agent hidup dan melapor.
        if (liveAge.HasValue && liveAge.Value.TotalSeconds <= ClientHealthThresholds.LiveStaleSeconds)
        {
            return new ClientHealth(Online, $"Live {FormatAge(liveAge.Value)} lalu");
        }

        // Belum terdaftar: tidak ada token, jadi tidak akan pernah ada live/upload.
        // Diperiksa sebelum upload/discovery supaya status ini selalu menang
        // untuk client tanpa token (alasan tampilannya soal pendaftaran, bukan soal mati).
        if (!signals.Enrolled)
        {
            return discoveryAge.HasValue
                ? new ClientHealth(NotEnrolled, $"Belum terdaftar — terakhir terlihat di LAN {FormatAge(discoveryAge.Value)} lalu")
                : new ClientHealth(NotEnrolled, "Belum terdaftar — belum pernah terlihat di LAN");
        }

        // Upload segar tapi live basi: agent masih mengunggah interval, hanya
        // kanal live-nya yang diam. Agent-nya hidup → Online, dengan catatan
        // supaya dashboard tidak mengira live-nya juga segar.
        if (uploadAge.HasValue && uploadAge.Value.TotalSeconds <= ClientHealthThresholds.UploadStaleSeconds)
        {
            return liveAge.HasValue
                ? new ClientHealth(Online, $"Upload {FormatAge(uploadAge.Value)} lalu · live terakhir {FormatAge(liveAge.Value)} lalu")
                : new ClientHealth(Online, $"Upload {FormatAge(uploadAge.Value)} lalu · belum ada live");
        }

        // PC terlihat di LAN tapi pelapornya (live + upload) diam.
        if (discoveryAge.HasValue && discoveryAge.Value.TotalSeconds <= ClientHealthThresholds.DiscoveryStaleSeconds)
        {
            var silentAge = MinAge(liveAge, uploadAge);
            var silent = silentAge.HasValue ? $"selama {FormatAge(silentAge.Value)}" : "sama sekali";
            return new ClientHealth(AgentIssue,
                $"PC terlihat di LAN {FormatAge(discoveryAge.Value)} lalu tapi tidak ada live/upload {silent}");
        }

        // Ketiganya basi (atau tidak ada sama sekali): PC mati/tidur.
        var lastAge = MaxAge(liveAge, uploadAge, discoveryAge);
        return lastAge.HasValue
            ? new ClientHealth(PcOff, $"Tidak ada live/upload/discovery — terakhir terlihat {FormatAge(lastAge.Value)} lalu")
            : new ClientHealth(PcOff, "Belum pernah terlihat — tidak ada live/upload/discovery");
    }

    private static TimeSpan? Age(DateTimeOffset? timestamp, DateTimeOffset now)
        => timestamp.HasValue ? now - timestamp.Value : null;

    private static TimeSpan? MinAge(params TimeSpan?[] ages)
    {
        TimeSpan? min = null;
        foreach (var age in ages)
        {
            if (age.HasValue && (!min.HasValue || age.Value < min.Value))
            {
                min = age;
            }
        }
        return min;
    }

    private static TimeSpan? MaxAge(params TimeSpan?[] ages)
    {
        TimeSpan? max = null;
        foreach (var age in ages)
        {
            if (age.HasValue && (!max.HasValue || age.Value > max.Value))
            {
                max = age;
            }
        }
        return max;
    }

    /// <summary>Umur dalam Bahasa Indonesia singkat: "2 dtk" / "5 mnt" / "2 jam 5 mnt".</summary>
    internal static string FormatAge(TimeSpan age)
    {
        var seconds = Math.Max(0, (long)Math.Round(age.TotalSeconds));
        if (seconds < 60)
        {
            return $"{seconds} dtk";
        }

        var minutes = seconds / 60;
        if (minutes < 60)
        {
            return $"{minutes} mnt";
        }

        return $"{minutes / 60} jam {minutes % 60} mnt";
    }
}
