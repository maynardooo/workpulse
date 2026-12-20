using MonitoringKantor.Installer;

namespace MonitoringKantor.Installer.Implementation;

public sealed class AclApplicator : IAclApplicator, IDisposable
{
    private readonly IFileSystem _fileSystem;
    private readonly IProcessRunner _processRunner;

    public AclApplicator(IFileSystem? fileSystem = null, IProcessRunner? processRunner = null)
    {
        _fileSystem = fileSystem ?? new FileSystem();
        _processRunner = processRunner ?? new ProcessRunner();
    }

    public async Task ApplyAdminOnlyAclAsync(string folderPath, CancellationToken ct)
    {
        Guard.ThrowIfNullOrWhiteSpace(folderPath, nameof(folderPath));

        if (!_fileSystem.DirectoryExists(folderPath))
        {
            _fileSystem.CreateDirectory(folderPath);
        }

        var logPath = Path.Combine(Path.GetTempPath(), "MonitoringKantor-Install.log");
        File.AppendAllText(logPath, $"[acl] Applying admin-only ACL to {folderPath}{Environment.NewLine}");

        // icacls tidak mengenal parameter -Path/-AclObject (gaya PowerShell).
        // Sintaks yang benar: icacls "<path>" /inheritance:r
        //   /grant:r "NT AUTHORITY\SYSTEM:(OI)(CI)F"
        //   /grant:r "BUILTIN\Administrators:(OI)(CI)F"
        // /inheritance:r menghapus ACE warisan; kedua /grant:r memberi Full Control
        // (OI+CI) hanya kepada SYSTEM dan Administrators.
        var arguments = $@"""{folderPath}"" /inheritance:r /grant:r ""NT AUTHORITY\SYSTEM:(OI)(CI)F"" /grant:r ""BUILTIN\Administrators:(OI)(CI)F""";
        var exitCode = await _processRunner.RunAsync("icacls.exe", arguments, ct).ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"`icacls {arguments}` exited with code {exitCode}.");
        }
    }

    public void Dispose()
    {
    }
}