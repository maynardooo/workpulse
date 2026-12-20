using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace WorkPulse.Service.IPC;

/// <summary>
/// Validator urutan <see cref="AgentMessage.MonotonicSequence"/> per SID untuk
/// melindungi catatan dari perubahan jam sistem dan duplikasi/replay.
/// </summary>
public sealed class MonotonicSequenceValidator
{
    private readonly ILogger<MonotonicSequenceValidator> _logger;
    private readonly ConcurrentDictionary<string, long> _lastSequenceBySid = new();

    public MonotonicSequenceValidator(ILogger<MonotonicSequenceValidator> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public bool TryValidate(string sessionId, long sequence, out bool duplicate)
    {
        duplicate = false;
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            _logger.LogDebug("Monotonic validation skipped for empty sessionId");
            return true;
        }

        if (!_lastSequenceBySid.TryGetValue(sessionId, out var last))
        {
            _lastSequenceBySid[sessionId] = sequence;
            return true;
        }

        if (sequence > last)
        {
            _lastSequenceBySid[sessionId] = sequence;
            return true;
        }

        if (sequence == last)
        {
            duplicate = true;
            _logger.LogDebug("Duplicate monotonic sequence for {SessionId}: {Sequence}", sessionId, sequence);
            return false;
        }

        _logger.LogWarning(
            "Rejected out-of-order monotonic sequence for {SessionId}: last={LastSequence}, incoming={Sequence}",
            sessionId, last, sequence);
        return false;
    }

    public void ResetSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        _lastSequenceBySid.TryRemove(sessionId, out _);
        _logger.LogDebug("Reset monotonic sequence state for {SessionId}", sessionId);
    }
}