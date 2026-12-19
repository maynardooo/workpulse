using MonitoringKantor.Installer;

namespace MonitoringKantor.Installer;

public sealed class BrowserPolicyDefaults
{
    public static BrowserExtensionPolicies Default { get; } = new BrowserExtensionPolicies(
        ChromeExtensionId: "<CHROME_EXTENSION_ID>",
        ChromeUpdateUrl: "https://clients2.google.com/service/update2/crx",
        EdgeExtensionId: "<EDGE_EXTENSION_ID>",
        EdgeUpdateUrl: "https://edge.microsoft.com/extensionwebstoreapi/v1/offers/",
        FirefoxExtensionId: "<FIREFOX_EXTENSION_ID>",
        FirefoxPoliciesPath: @"C:\Program Files\Mozilla Firefox\distribution\policies.json",
        FirefoxDistributionDirectory: @"C:\Program Files\Mozilla Firefox\distribution");
}