namespace MonitoringKantor.Installer;

public sealed record BrowserExtensionPolicies(
    string ChromeExtensionId,
    string ChromeUpdateUrl,
    string EdgeExtensionId,
    string EdgeUpdateUrl,
    string FirefoxExtensionId,
    string FirefoxPoliciesPath,
    string FirefoxDistributionDirectory);

public static class BrowserPolicyDefaults
{
    public static BrowserExtensionPolicies Default => new(
        ChromeExtensionId: "",
        ChromeUpdateUrl: "https://clients2.google.com/service/update2/crx",
        EdgeExtensionId: "",
        EdgeUpdateUrl: "https://edge.microsoft.com/extensionwebstoreapi/v1/offers/",
        FirefoxExtensionId: "monitoring-kantor@example.local",
        FirefoxPoliciesPath: @"C:\Program Files\Mozilla Firefox\distribution\policies.json",
        FirefoxDistributionDirectory: @"C:\Program Files\Mozilla Firefox\distribution");
}