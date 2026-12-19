namespace MonitoringKantor.Installer;

public interface IRegistry
{
    Task WriteStringValueAsync(string hive, string subKey, string valueName, string value, CancellationToken ct);
    Task DeleteValueAsync(string hive, string subKey, string valueName, CancellationToken ct);
    Task DeleteKeyAsync(string hive, string subKey, CancellationToken ct);
    Task<bool> ValueExistsAsync(string hive, string subKey, string valueName, CancellationToken ct);
}