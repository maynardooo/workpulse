namespace WorkPulse.Server.Models;

/// <summary>
/// Satu baris JSONL: transisi state yang telah selesai (start → end).
/// Field sesuai skema ground truth: start, end, dur, state, app, title.
/// </summary>
public sealed record ActivityLine
{
    public required DateTimeOffset Start { get; init; }
    public required DateTimeOffset End { get; init; }
    public required int Dur { get; init; }
    public required ComputerState State { get; init; }
    public required string App { get; init; }
    public required string Title { get; init; }
}
