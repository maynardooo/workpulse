using System.Threading;

namespace WorkPulse.Server.Services;

/// <summary>
/// Mengelola SemaphoreSlim per kunci (client_id, date) supaya
/// batch paralel untuk klien+hari yang sama tidak bertabrakan,
/// tanpa lock global.
/// </summary>
public sealed class LockManager
{
    private readonly Dictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public SemaphoreSlim GetLock(string clientId, string date)
    {
        var key = $"{clientId}:{date}";
        lock (_gate)
        {
            if (!_locks.TryGetValue(key, out var semaphore))
            {
                semaphore = new SemaphoreSlim(1, 1);
                _locks[key] = semaphore;
            }
            return semaphore;
        }
    }
}
