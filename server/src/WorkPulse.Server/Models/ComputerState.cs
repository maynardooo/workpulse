namespace WorkPulse.Server.Models;

/// <summary>
/// Enam state siklus hidup komputer dari boot sampai shutdown (v2).
/// Setiap waktu diklasifikasikan ke salah satu state ini.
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
