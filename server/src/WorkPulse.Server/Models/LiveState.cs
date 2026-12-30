namespace WorkPulse.Server.Models;

/// <summary>
/// Status live terakhir yang dilaporkan sebuah client. Ephemeral: hanya di
/// memori server, tidak pernah ditulis ke JSONL/SQLite. Hilang saat restart.
/// Pengecualian: AgentVersion yang dilaporkan ikut ditulis ke SQLite
/// (tabel client_agent_versions) supaya versi tetap tampil setelah restart.
/// </summary>
public sealed record LiveState
{
    public required string ClientId { get; init; }
    public required int State { get; init; }
    public required string App { get; init; }
    public required string Title { get; init; }
    public required DateTimeOffset Since { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>
    /// Versi agent yang dilaporkan client di POST /live (mis. "2.4.1").
    /// Null bila client lama tidak mengirimkannya.
    /// </summary>
    public string? AgentVersion { get; init; }

    /// <summary>
    /// Selisih jam terakhir yang dilaporkan client di POST /live
    /// (field clock_*). Null bila client belum pernah melaporkannya
    /// (atau field-nya tidak valid — diabaikan, bukan error).
    /// Persistensi di SQLite, bukan di sini (lihat
    /// <see cref="ClockOffset"/>).
    /// </summary>
    public ClockOffset? ClockOffset { get; init; }
}
