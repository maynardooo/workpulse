namespace MonitoringKantor.Installer;

public sealed record BrowserExtensionPolicies(
    string ChromeExtensionId,
    string ChromeUpdateUrl,
    string EdgeExtensionId,
    string EdgeUpdateUrl,
    string FirefoxExtensionId,
    string FirefoxPoliciesPath,
    string FirefoxDistributionDirectory);
