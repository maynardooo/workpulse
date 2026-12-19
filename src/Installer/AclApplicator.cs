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
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);

        if (!_fileSystem.DirectoryExists(folderPath))
        {
            _fileSystem.CreateDirectory(folderPath);
        }

        var logPath = Path.Combine(Path.GetTempPath(), "MonitoringKantor-Install.log");
        await File.AppendAllTextAsync(logPath, $"[acl] Applying admin-only ACL to {folderPath}{Environment.NewLine}", ct).ConfigureAwait(false);

        var arguments = $@"-Path ""{folderPath}"" -AclObject ""(OI)(CI)(F)NT AUTHORITY\SYSTEM;(A;;FA;;;SYSTEM)(A;;FA;;;BA)""";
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