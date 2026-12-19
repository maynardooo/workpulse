namespace MonitoringKantor.Installer;

public interface IProcessRunner
{
    Task<int> RunAsync(string fileName, string arguments, CancellationToken ct);
}