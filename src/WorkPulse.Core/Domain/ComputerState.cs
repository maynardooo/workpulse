namespace WorkPulse.Core.Domain;

/// <summary>
/// Enam state siklus hidup komputer dari boot sampai shutdown (v2).
/// Setiap waktu diklasifikasikan ke salah satu state ini; timeline
/// berkelanjutan tanpa celah.
/// </summary>
public enum ComputerState
{
    /// <summary>Service jalan di Session 0 setelah boot, belum ada user login.</summary>
    BootLoginScreen,
    /// <summary>Sudah login, desktop kosong, atau tidak ada input &gt; threshold idle.</summary>
    DesktopIdle,
    /// <summary>Berinteraksi dengan aplikasi foreground.</summary>
    ActiveApp,
    /// <summary>Layar terkunci (Win+L / otomatis).</summary>
    Locked,
    /// <summary>Mode tidur/hibernate; durasi tidak dihitung sebagai aktif.</summary>
    SleepHibernate,
    /// <summary>Sistem dimatikan/restart; penanda akhir hari.</summary>
    Shutdown
}

/// <summary>
/// Satu baris JSONL: transisi state yang telah selesai (start → end).
/// Ditulis segera saat transisi terjadi, bukan ditahan sampai tengah malam.
/// </summary>
public sealed record StateTransition
{
    public required DateTimeOffset Start { get; init; }
    public required DateTimeOffset End { get; init; }
    public required int Dur { get; init; }
    public required ComputerState State { get; init; }
    public required string App { get; init; }
    public required string Title { get; init; }

    public static StateTransition Create(
        DateTimeOffset start, DateTimeOffset end, ComputerState state,
        string app, string title)
    {
        var dur = (int)(end - start).TotalSeconds;
        if (dur < 0)
            throw new ArgumentException($"Durasi tidak boleh negatif: {start:O} → {end:O}.", nameof(end));
        return new StateTransition
        {
            Start = start,
            End = end,
            Dur = dur,
            State = state,
            App = app,
            Title = title
        };
    }
}

/// <summary>
/// Event yang dikirim Agen ke Service saat state berubah (debounce 2 detik).
/// Ini adalah pesan pipe, bukan data yang disimpan langsung sebagai JSONL.
/// </summary>
public sealed record StateTransitionEvent
{
    public required DateTimeOffset Timestamp { get; init; }
    public required ComputerState State { get; init; }
    public required string App { get; init; }
    public required string Title { get; init; }
}