namespace WorkPulse.Service.Uploader;

/// <summary>
/// Proteksi simetris untuk token client (DPAPI di Windows).
/// Dipisah sebagai interface supaya pendaftaran + token store bisa dites
/// di Linux dengan fake.
/// </summary>
public interface ITokenProtector
{
    byte[] Protect(byte[] plaintext);
    byte[] Unprotect(byte[] protectedBytes);
}
