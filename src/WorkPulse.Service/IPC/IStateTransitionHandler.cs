using System.Threading;
using WorkPulse.Core.Domain;

namespace WorkPulse.Service.IPC;

/// <summary>
/// Hasil pemrosesan event transisi state oleh Service.
/// Memberi tahu Agent apakah event diterapkan atau diabaikan beserta alasannya.
/// </summary>
public sealed record ApplyAgentResult
{
    public bool Applied { get; init; }
    public string? IgnoreReason { get; init; } // null jika Applied=true
    public string? ErrorCode { get; init; } // null jika Applied=true

    public static ApplyAgentResult AppliedResult { get; } = new() { Applied = true };
    public static ApplyAgentResult IgnoredLocked { get; } = new()
    {
        Applied = false,
        IgnoreReason = "session_locked",
        ErrorCode = "ignored_locked"
    };
    public static ApplyAgentResult IgnoredStaleTimestamp { get; } = new()
    {
        Applied = false,
        IgnoreReason = "stale_timestamp",
        ErrorCode = "ignored_stale_timestamp"
    };
    public static ApplyAgentResult IgnoredSleepHibernate { get; } = new()
    {
        Applied = false,
        IgnoreReason = "sleep_hibernate",
        ErrorCode = "ignored_sleep_hibernate"
    };
    public static ApplyAgentResult IgnoredShutdown { get; } = new()
    {
        Applied = false,
        IgnoreReason = "shutdown",
        ErrorCode = "ignored_shutdown"
    };
    public static ApplyAgentResult IgnoredExcluded { get; } = new()
    {
        Applied = false,
        IgnoreReason = "excluded",
        ErrorCode = "ignored_excluded"
    };
}

/// <summary>
/// Handler untuk event transisi state yang dikirim Agen via Named Pipe.
/// Implementasi memanggil StateMachine.ApplyAgentEvent.
/// </summary>
public interface IStateTransitionHandler
{
    Task<ApplyAgentResult> HandleAsync(StateTransitionEvent transitionEvent, CancellationToken cancellationToken = default);
}