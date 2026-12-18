namespace MonitoringKantor.Browser;

public sealed class BrowserStateCache(TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Dictionary<BrowserKind, Entry> _entries = [];
    private readonly object _sync = new();

    public bool Apply(BrowserSnapshot snapshot)
    {
        BrowserSnapshotValidator.ValidateAndThrow(snapshot);
        lock (_sync)
        {
            if (_entries.TryGetValue(snapshot.Browser, out var current) &&
                current.Snapshot.SessionId == snapshot.SessionId && snapshot.Sequence <= current.Snapshot.Sequence)
                return false;
            _entries[snapshot.Browser] = new Entry(snapshot, _timeProvider.GetTimestamp());
            return true;
        }
    }

    public BrowserSnapshot? Get(BrowserKind browser)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(browser, out var entry)) return null;
            if (!IsFresh(entry)) { _entries.Remove(browser); return null; }
            return entry.Snapshot;
        }
    }

    public IReadOnlyList<BrowserSnapshot> GetAllFresh()
    {
        lock (_sync)
        {
            var stale = _entries.Where(x => !IsFresh(x.Value)).Select(x => x.Key).ToArray();
            foreach (var browser in stale) _entries.Remove(browser);
            return _entries.Values.Select(x => x.Snapshot).ToArray();
        }
    }

    public void Remove(BrowserKind browser) { lock (_sync) _entries.Remove(browser); }
    public void Clear() { lock (_sync) _entries.Clear(); }

    private bool IsFresh(Entry entry) =>
        _timeProvider.GetElapsedTime(entry.ReceivedAt) < BrowserProtocol.SnapshotLifetime;

    private sealed record Entry(BrowserSnapshot Snapshot, long ReceivedAt);
}
