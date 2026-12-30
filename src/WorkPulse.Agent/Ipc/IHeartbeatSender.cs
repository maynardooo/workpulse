namespace WorkPulse.Agent.Ipc;

/// <summary>
/// Pengirim pesan heartbeat Agen → Service lewat pipe.
/// Dipisah sebagai interface agar <see cref="ObservationHeartbeat"/> bisa diuji
/// di Linux dengan fake, sementara implementasi aslinya
/// (<see cref="StateTransitionSender"/>) hanya jalan di Windows.
/// Mengembalikan true hanya bila Service menjawab heartbeat_ack.
/// </summary>
public interface IHeartbeatSender
{
    Task<bool> SendHeartbeatAsync(CancellationToken cancellationToken = default);
}
