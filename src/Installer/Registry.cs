using MonitoringKantor.Installer;

namespace MonitoringKantor.Installer.Implementation;

public sealed class RegistryController : IRegistry, IDisposable
{
    private readonly IProcessRunner _runner;

    public RegistryController(IProcessRunner? runner = null)
    {
        _runner = runner ?? new ProcessRunner();
    }

    public Task WriteStringValueAsync(string hive, string subKey, string valueName, string value, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hive);
        ArgumentException.ThrowIfNullOrWhiteSpace(subKey);

        var hiveKey = hive.Replace("HKEY_LOCAL_MACHINE", "HKLM", StringComparison.OrdinalIgnoreCase);
        var fullKey = $"{hiveKey}\\{subKey.TrimStart('\\')}";
        var fullPath = $@"""{fullKey}""";
        var arguments = $"add {fullPath} /v {valueName} /t REG_SZ /d \"{value}\" /f";
        return ExecuteRegAsync(arguments, ct);
    }

    public Task DeleteValueAsync(string hive, string subKey, string valueName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hive);
        ArgumentException.ThrowIfNullOrWhiteSpace(subKey);

        var hiveKey = hive.Replace("HKEY_LOCAL_MACHINE", "HKLM", StringComparison.OrdinalIgnoreCase);
        var fullKey = $"{hiveKey}\\{subKey.TrimStart('\\')}";
        var fullPath = $@"""{fullKey}""";
        var arguments = $"delete {fullPath} /v {valueName} /f";
        return ExecuteRegAsync(arguments, ct);
    }

    public Task DeleteKeyAsync(string hive, string subKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hive);
        ArgumentException.ThrowIfNullOrWhiteSpace(subKey);

        var hiveKey = hive.Replace("HKEY_LOCAL_MACHINE", "HKLM", StringComparison.OrdinalIgnoreCase);
        var fullKey = $"{hiveKey}\\{subKey.TrimStart('\\')}";
        var fullPath = $@"""{fullKey}""";
        var arguments = $"delete {fullPath} /f";
        return ExecuteRegAsync(arguments, ct);
    }

    public Task<bool> ValueExistsAsync(string hive, string subKey, string valueName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hive);
        ArgumentException.ThrowIfNullOrWhiteSpace(subKey);

        var hiveKey = hive.Replace("HKEY_LOCAL_MACHINE", "HKLM", StringComparison.OrdinalIgnoreCase);
        var fullKey = $"{hiveKey}\\{subKey.TrimStart('\\')}";
        var arguments = $"query {fullKey} /v {valueName}";

        try
        {
            var exitCode = _runner.RunAsync("reg.exe", arguments, ct).GetAwaiter().GetResult();
            return Task.FromResult(exitCode == 0);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    private async Task ExecuteRegAsync(string arguments, CancellationToken ct)
    {
        var exitCode = await _runner.RunAsync("reg.exe", arguments, ct).ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"`reg {arguments}` exited with code {exitCode}.");
        }
    }

    public void Dispose()
    {
    }
}