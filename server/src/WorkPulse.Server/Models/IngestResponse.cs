namespace WorkPulse.Server.Models;

/// <summary>
/// Response JSON untuk endpoint /ingest.
/// </summary>
public sealed record IngestResponse
{
    public int Accepted { get; init; }
    public int Duplicates { get; init; }
    public int Rejected { get; init; }

    /// <summary>
    /// Baris valid yang dibuang karena cocok dengan daftar pengecualian
    /// (Fase 5.1) — tidak ditulis ke JSONL/SQLite.
    /// </summary>
    public int Excluded { get; init; }

    public List<RejectionError> Errors { get; init; } = new();
}

/// <summary>
/// Alasan penolakan satu baris dengan indeks baris dalam batch.
/// </summary>
public sealed record RejectionError
{
    public int Index { get; init; }
    public string Reason { get; init; } = string.Empty;
}
