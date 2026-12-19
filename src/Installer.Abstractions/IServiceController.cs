namespace MonitoringKantor.Installer;

public interface IServiceController
{
    Task CreateAsync(string serviceName, string binPath, CancellationToken ct);
    Task SetRecoveryAsync(string serviceName, int resetPeriodDays, int restartDelayMs, CancellationToken ct);
    Task StartAsync(string serviceName, CancellationToken ct);
    Task StopAsync(string serviceName, CancellationToken ct);
    Task DeleteAsync(string serviceName, CancellationToken ct);
}