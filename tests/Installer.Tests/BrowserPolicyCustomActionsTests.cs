using FluentAssertions;
using MonitoringKantor.Installer;
using MonitoringKantor.Installer.CustomActions;
using MonitoringKantor.Installer.Implementation;
using Xunit;

namespace MonitoringKantor.Installer.Tests;

public class BrowserPolicyCustomActionsTests
{
    private sealed class FakeRegistry : IRegistry
    {
        public Dictionary<string, string> Writes { get; } = new();
        public Dictionary<string, string> Deletes { get; } = new();
        public Task WriteStringValueAsync(string hive, string subKey, string valueName, string value, CancellationToken ct)
        {
            Writes[$"{hive}|{subKey}|{valueName}"] = value;
            return Task.CompletedTask;
        }

        public Task DeleteValueAsync(string hive, string subKey, string valueName, CancellationToken ct)
        {
            Deletes[$"{hive}|{subKey}|{valueName}"] = string.Empty;
            return Task.CompletedTask;
        }

        public Task DeleteKeyAsync(string hive, string subKey, CancellationToken ct)
        {
            Deletes[$"{hive}|{subKey}|"] = string.Empty;
            return Task.CompletedTask;
        }

        public Task<bool> ValueExistsAsync(string hive, string subKey, string valueName, CancellationToken ct)
        {
            return Task.FromResult(false);
        }
    }

    private sealed class FakeFileSystem : IFileSystem
    {
        public Dictionary<string, string> Files { get; } = new();
        public List<string> CreatedDirectories { get; } = new();
        public bool DirectoryExists(string path) => false;
        public void CreateDirectory(string path) => CreatedDirectories.Add(path);
        public Task WriteAllTextAsync(string path, string contents, CancellationToken ct)
        {
            Files[path] = contents;
            return Task.CompletedTask;
        }
        public bool FileExists(string path) => Files.ContainsKey(path);
        public void DeleteFile(string path) => Files.Remove(path);
        public string[] GetFiles(string path, string searchPattern) => Files.Keys.ToArray();
    }

    [Fact]
    public async Task ApplyChromePolicyAsync_should_write_force_install_registry_values()
    {
        var registry = new FakeRegistry();
        var policies = BrowserPolicyDefaults.Default;

        await BrowserPolicyCustomActions.ApplyChromePolicyAsync(policies.ChromeExtensionId, policies.ChromeUpdateUrl, registry, CancellationToken.None);

        registry.Writes.Should().ContainKey("HKEY_LOCAL_MACHINE|Software\\Policies\\Google\\Chrome\\ExtensionInstallForcelist|1");
        registry.Writes.Should().ContainKey("HKEY_LOCAL_MACHINE|Software\\Policies\\Microsoft\\Edge\\ExtensionInstallForcelist|1");
    }

    [Fact]
    public async Task ApplyFirefoxPolicyAsync_should_write_policies_json_with_extension_settings()
    {
        var fs = new FakeFileSystem();
        var policies = new BrowserExtensionPolicies(
            ChromeExtensionId: "<CHROME_EXTENSION_ID>",
            ChromeUpdateUrl: "https://clients2.google.com/service/update2/crx",
            EdgeExtensionId: "<EDGE_EXTENSION_ID>",
            EdgeUpdateUrl: "https://edge.microsoft.com/extensionwebstoreapi/v1/offers/",
            FirefoxExtensionId: "monitoring-kantor@example.local",
            FirefoxPoliciesPath: @"C:\Program Files\Mozilla Firefox\distribution\policies.json",
            FirefoxDistributionDirectory: @"C:\Program Files\Mozilla Firefox\distribution");

        await BrowserPolicyCustomActions.ApplyFirefoxPolicyAsync(policies.FirefoxExtensionId, policies.FirefoxPoliciesPath, policies.FirefoxDistributionDirectory, fs, CancellationToken.None);

        fs.CreatedDirectories.Should().Contain(policies.FirefoxDistributionDirectory);
        fs.Files.Should().ContainKey(policies.FirefoxPoliciesPath);
        fs.Files[policies.FirefoxPoliciesPath].Should().Contain(policies.FirefoxExtensionId);
    }
}