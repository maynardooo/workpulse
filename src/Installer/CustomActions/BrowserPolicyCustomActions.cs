using MonitoringKantor.Installer;

namespace MonitoringKantor.Installer.CustomActions;

public static class BrowserPolicyCustomActions
{
    public static async Task ApplyChromePolicyAsync(string extensionId, string updateUrl, IRegistry registry, CancellationToken ct)
    {
        Guard.ThrowIfNullOrWhiteSpace(extensionId, nameof(extensionId));
        Guard.ThrowIfNullOrWhiteSpace(updateUrl, nameof(updateUrl));

        var value = $"{extensionId};{updateUrl}";
        await registry.WriteStringValueAsync("HKEY_LOCAL_MACHINE", @"Software\Policies\Google\Chrome\ExtensionInstallForcelist", "1", value, ct).ConfigureAwait(false);
        await registry.WriteStringValueAsync("HKEY_LOCAL_MACHINE", @"Software\Policies\Microsoft\Edge\ExtensionInstallForcelist", "1", value, ct).ConfigureAwait(false);
    }

    public static async Task ApplyFirefoxPolicyAsync(string extensionId, string policiesPath, string distributionDirectory, IFileSystem fileSystem, CancellationToken ct)
    {
        Guard.ThrowIfNullOrWhiteSpace(extensionId, nameof(extensionId));
        Guard.ThrowIfNullOrWhiteSpace(policiesPath, nameof(policiesPath));
        Guard.ThrowIfNullOrWhiteSpace(distributionDirectory, nameof(distributionDirectory));

        if (!fileSystem.DirectoryExists(distributionDirectory))
        {
            fileSystem.CreateDirectory(distributionDirectory);
        }

        var policy = new
        {
            version = new VersionedPolicy { Version = 2 },
            extensions = new ExtensionsPolicy
            {
                Install = new Dictionary<string, BrowserExtensionPolicy>
                {
                    [extensionId] = new BrowserExtensionPolicy { InstallationMode = "normal_installed", Options = new BrowserExtensionOptions { IsAllowed = true } }
                }
            }
        };

        var payload = System.Text.Json.JsonSerializer.Serialize(policy, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        await fileSystem.WriteAllTextAsync(policiesPath, payload, ct).ConfigureAwait(false);
    }

    public static async Task RemoveBrowserPoliciesAsync(IRegistry registry, IFileSystem fileSystem, BrowserExtensionPolicies policies, CancellationToken ct)
    {
        try
        {
            await registry.DeleteValueAsync("HKEY_LOCAL_MACHINE", @"Software\Policies\Google\Chrome\ExtensionInstallForcelist", "1", ct).ConfigureAwait(false);
            await registry.DeleteValueAsync("HKEY_LOCAL_MACHINE", @"Software\Policies\Microsoft\Edge\ExtensionInstallForcelist", "1", ct).ConfigureAwait(false);
            await registry.DeleteKeyAsync("HKEY_LOCAL_MACHINE", @"Software\Policies\Google\Chrome\ExtensionInstallForcelist", ct).ConfigureAwait(false);
            await registry.DeleteKeyAsync("HKEY_LOCAL_MACHINE", @"Software\Policies\Microsoft\Edge\ExtensionInstallForcelist", ct).ConfigureAwait(false);
        }
        catch
        {
            // best-effort uninstall cleanup
        }

        try
        {
            if (fileSystem.FileExists(policies.FirefoxPoliciesPath))
            {
                fileSystem.DeleteFile(policies.FirefoxPoliciesPath);
            }
        }
        catch
        {
            // best-effort uninstall cleanup
        }
    }

    private sealed record VersionedPolicy
    {
        public int Version { get; init; }
    }

    private sealed record ExtensionsPolicy
    {
        public Dictionary<string, BrowserExtensionPolicy> Install { get; init; } = new();
    }

    private sealed record BrowserExtensionPolicy
    {
        public string InstallationMode { get; init; } = "normal_installed";
        public BrowserExtensionOptions? Options { get; init; }
    }

    private sealed record BrowserExtensionOptions
    {
        public bool IsAllowed { get; init; }
    }
}