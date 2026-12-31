namespace WorkPulse.Service.Update;

/// <summary>
/// Penanda "update available" dari field <c>update</c> di
/// GET /clients/{id}/config. Diteruskan <see cref="LiveState.LiveStateReporter"/>
/// ke <see cref="ClientUpdateService"/> — reporter hanya melaporkan, tidak
/// pernah mengunduh.
/// </summary>
public sealed record UpdateInfo(
    /// <summary>Versi Agent terbaru, mis. "1.0.41".</summary>
    string Version,
    /// <summary>SHA-256 hex paket (64 karakter) — HARUS cocok sebelum tukar.</summary>
    string Sha256,
    /// <summary>URL paket, relatif terhadap ServerBaseUrl (mis. "/client/updates/package/1.0.41").</summary>
    string Url,
    /// <summary>Versi Service minimal yang boleh memakai paket ini; null = tanpa syarat.</summary>
    string? MinServiceVersion,
    /// <summary>Ukuran paket (byte) menurut manifest; 0 = tidak diketahui.</summary>
    long SizeBytes,
    long Sequence = 0,
    string Kind = "update",
    string? KeyId = null);
