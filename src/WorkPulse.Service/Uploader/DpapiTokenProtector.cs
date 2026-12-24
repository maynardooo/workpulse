using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace WorkPulse.Service.Uploader;

/// <summary>
/// Proteksi token via DPAPI machine-scope (LocalMachine): bisa dibuka
/// proses SYSTEM (Service) maupun admin, tanpa user login.
/// Hanya tersedia di Windows.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiTokenProtector : ITokenProtector
{
    public byte[] Protect(byte[] plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        return ProtectedData.Protect(plaintext, optionalEntropy: null, DataProtectionScope.LocalMachine);
    }

    public byte[] Unprotect(byte[] protectedBytes)
    {
        ArgumentNullException.ThrowIfNull(protectedBytes);
        return ProtectedData.Unprotect(protectedBytes, optionalEntropy: null, DataProtectionScope.LocalMachine);
    }
}
