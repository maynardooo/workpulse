using WorkPulse.Core.Domain;

namespace WorkPulse.Service.LiveState;

/// <summary>
/// Snapshot interval yang sedang terbuka di <see cref="StateMachine"/>:
/// state/app/title saat ini + kapan state ini mulai. Satu-satunya data
/// yang dikirim reporter live-state — tidak pernah menulis JSONL.
/// </summary>
public sealed record LiveStateSnapshot(ComputerState State, string App, string Title, DateTimeOffset Since);
