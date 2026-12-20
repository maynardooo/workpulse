using MonitoringKantor.Installer;

namespace MonitoringKantor.Installer.Implementation;

public sealed class ServiceController : IServiceController
{
    private readonly IProcessRunner _runner;

    public ServiceController(IProcessRunner runner)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
    }

    public Task CreateAsync(string serviceName, string binPath, CancellationToken ct)
    {
        Guard.ThrowIfNullOrWhiteSpace(serviceName, nameof(serviceName));
        Guard.ThrowIfNullOrWhiteSpace(binPath, nameof(binPath));

        var quotedBinPath = binPath.Contains(' ') ? $"\"{binPath}\"" : binPath;
        var arguments = $"create {serviceName} binPath= {quotedBinPath} start= auto obj= LocalSystem errorcontrol= severe";
        return ExecuteScAsync(arguments, ct);
    }

    public Task SetRecoveryAsync(string serviceName, int resetPeriodDays, int restartDelayMs, CancellationToken ct)
    {
        Guard.ThrowIfNullOrWhiteSpace(serviceName, nameof(serviceName));
        if (resetPeriodDays <= 0) throw new ArgumentOutOfRangeException(nameof(resetPeriodDays));
        if (restartDelayMs <= 0) throw new ArgumentOutOfRangeException(nameof(restartDelayMs));

        var arguments = $"failure {serviceName} reset= {resetPeriodDays * 86400} actions= restart/{restartDelayMs}";
        return ExecuteScAsync(arguments, ct);
    }

    public Task StartAsync(string serviceName, CancellationToken ct)
    {
        Guard.ThrowIfNullOrWhiteSpace(serviceName, nameof(serviceName));
        return ExecuteScAsync($"start {serviceName}", ct);
    }

    public Task StopAsync(string serviceName, CancellationToken ct)
    {
        Guard.ThrowIfNullOrWhiteSpace(serviceName, nameof(serviceName));
        return ExecuteScAsync($"stop {serviceName}", ct);
    }

    public Task DeleteAsync(string serviceName, CancellationToken ct)
    {
        Guard.ThrowIfNullOrWhiteSpace(serviceName, nameof(serviceName));
        return ExecuteScAsync($"delete {serviceName}", ct);
    }

    private async Task ExecuteScAsync(string arguments, CancellationToken ct)
    {
        var exitCode = await _runner.RunAsync("sc.exe", arguments, ct).ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"`sc {arguments}` exited with code {exitCode}.");
        }
    }
}