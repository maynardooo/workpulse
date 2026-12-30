using System.Collections.Concurrent;
using WorkPulse.Server.Models;

namespace WorkPulse.Server.Services;

/// <summary>
/// Penyimpan live state per client (in-memory). Live itu ephemeral:
/// yang penting status TERBARU, bukan riwayat.
/// </summary>
public sealed class LiveStateStore
{
    private readonly ConcurrentDictionary<string, LiveState> _states = new(StringComparer.Ordinal);

    public void Set(LiveState state) => _states[state.ClientId] = state;

    public bool TryGet(string clientId, out LiveState? state) => _states.TryGetValue(clientId, out state);
}
