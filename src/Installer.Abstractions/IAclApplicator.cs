namespace MonitoringKantor.Installer;

public interface IAclApplicator
{
    Task ApplyAdminOnlyAclAsync(string folderPath, CancellationToken ct);
}