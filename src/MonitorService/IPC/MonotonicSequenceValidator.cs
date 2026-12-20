using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace MonitoringKantor.Service.IPC;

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

    /// <summary>
    /// Menentukan apakah pesan dengan <paramref name="sessionId"/> dan
    /// <paramref name="sequence"/> diterima. Aturan:
    /// - Lebih tinggi dari sebelumnya: diterima.
    /// - Sama dengan sebelumnya: duplikat.
    /// - Lebih rendah dari sebelumnya: ditolak.
    /// </summary>
    /// <returns>
    /// <c>true</c> jika pesan valid; <c>false</c> jika duplikat atau melanggar urutan.
    /// </returns>
    public bool TryValidate(string sessionId, long sequence, out bool duplicate)
    {
        duplicate = false;
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            _logger.LogDebug("Monotonic validation skipped for empty sessionId");
            return true;
        }

        // Pesan pertama untuk sesi ini: terima apa pun sequence-nya dan catat.
        // (AddOrUpdate lama menyimpan sequence lalu membandingkannya dengan dirinya
        // sendiri, sehingga pesan pertama selalu ditolak sebagai "duplikat".)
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

    /// <summary>
    /// Menandai bahwa sesi telah melakukan handshake ulang (mis. setelah reconnect).
    /// Sequence berikutnya dianggap dasar baru untuk SID tersebut.
    /// </summary>
    public void ResetSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        _lastSequenceBySid.TryRemove(sessionId, out _);
        _logger.LogDebug("Reset monotonic sequence state for {SessionId}", sessionId);
    }
}
