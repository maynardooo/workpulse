// Entry point MSI custom action (DTF) yang dipanggil CustomActions.wxs.
// Semua action di sini dijalankan deferred dengan Impersonate="no" sehingga akses
// property MSI terbatas; seluruh nilai sudah default/hardcode sesuai desain Tugas 8.
// Pemanggilan async helper dibungkus GetAwaiter().GetResult() — aman untuk thread
// worker MSI (tanpa SynchronizationContext) dan tetap mengekan error ke log MSI.
using WixToolset.Dtf.WindowsInstaller;
using MonitoringKantor.Installer.Implementation;

namespace MonitoringKantor.Installer.CustomActions;

public static class CustomActionEntryPoints
{
    private const string DataFolderPath = @"C:\ProgramData\MonitoringKantor\Data";
    private const string LogsServiceFolderPath = @"C:\ProgramData\MonitoringKantor\Logs\Service";
    private const string ServiceName = "MonitoringKantorService";
    private const int RecoveryResetPeriodDays = 1; // reset counter failure 1 hari = 86400 detik
    private const int RecoveryRestartDelayMs = 60000; // restart service 60 detik setelah failure

    /// <summary>Membuat folder Data dan menerapkan ACL admin-only.</summary>
    [CustomAction]
    public static ActionResult SetAclOnDataFolder(Session session)
    {
        Guard.ThrowIfNull(session, nameof(session));
        try
        {
            session.Log($"SetAclOnDataFolder: menerapkan ACL admin-only pada \"{DataFolderPath}\"...");
            new AclApplicator()
                .ApplyAdminOnlyAclAsync(DataFolderPath, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            session.Log("SetAclOnDataFolder: selesai.");
            return ActionResult.Success;
        }
        catch (Exception ex)
        {
            session.Log($"SetAclOnDataFolder GAGAL: {ex}");
            return ActionResult.Failure;
        }
    }

    /// <summary>Membuat folder Logs\Service dan menerapkan ACL admin-only.</summary>
    [CustomAction]
    public static ActionResult SetAclOnLogsFolder(Session session)
    {
        Guard.ThrowIfNull(session, nameof(session));
        try
        {
            session.Log($"SetAclOnLogsFolder: menerapkan ACL admin-only pada \"{LogsServiceFolderPath}\"...");
            new AclApplicator()
                .ApplyAdminOnlyAclAsync(LogsServiceFolderPath, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            session.Log("SetAclOnLogsFolder: selesai.");
            return ActionResult.Success;
        }
        catch (Exception ex)
        {
            session.Log($"SetAclOnLogsFolder GAGAL: {ex}");
            return ActionResult.Failure;
        }
    }

    /// <summary>Menulis registry force-install Chrome/Edge dan policies.json Firefox.</summary>
    [CustomAction]
    public static ActionResult ApplyBrowserPolicies(Session session)
    {
        Guard.ThrowIfNull(session, nameof(session));
        try
        {
            var policies = BrowserPolicyDefaults.Default;
            var registry = new RegistryController();
            var fileSystem = new FileSystem();

            session.Log($"ApplyBrowserPolicies: menulis ExtensionInstallForcelist Chrome/Edge (ID \"{policies.ChromeExtensionId}\")...");
            BrowserPolicyCustomActions
                .ApplyChromePolicyAsync(policies.ChromeExtensionId, policies.ChromeUpdateUrl, registry, CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            session.Log($"ApplyBrowserPolicies: menulis policies.json Firefox pada \"{policies.FirefoxPoliciesPath}\"...");
            BrowserPolicyCustomActions
                .ApplyFirefoxPolicyAsync(policies.FirefoxExtensionId, policies.FirefoxPoliciesPath, policies.FirefoxDistributionDirectory, fileSystem, CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            session.Log("ApplyBrowserPolicies: selesai.");
            return ActionResult.Success;
        }
        catch (Exception ex)
        {
            session.Log($"ApplyBrowserPolicies GAGAL: {ex}");
            return ActionResult.Failure;
        }
    }

    /// <summary>Menghapus registry force-install Chrome/Edge dan policies.json Firefox (uninstall).</summary>
    [CustomAction]
    public static ActionResult RemoveBrowserPolicies(Session session)
    {
        Guard.ThrowIfNull(session, nameof(session));
        try
        {
            var policies = BrowserPolicyDefaults.Default;
            var registry = new RegistryController();
            var fileSystem = new FileSystem();

            session.Log("RemoveBrowserPolicies: membersihkan registry Chrome/Edge dan policies.json Firefox...");
            BrowserPolicyCustomActions
                .RemoveBrowserPoliciesAsync(registry, fileSystem, policies, CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            session.Log("RemoveBrowserPolicies: selesai.");
            return ActionResult.Success;
        }
        catch (Exception ex)
        {
            session.Log($"RemoveBrowserPolicies GAGAL: {ex}");
            return ActionResult.Failure;
        }
    }

    /// <summary>Mengonfigurasi service recovery (sc failure) untuk MonitoringKantorService.</summary>
    [CustomAction]
    public static ActionResult SetServiceRecovery(Session session)
    {
        Guard.ThrowIfNull(session, nameof(session));
        try
        {
            session.Log($"SetServiceRecovery: mengonfigurasi recovery untuk \"{ServiceName}\" (reset {RecoveryResetPeriodDays} hari, restart {RecoveryRestartDelayMs} ms)...");
            var serviceController = new ServiceController(new ProcessRunner());
            serviceController
                .SetRecoveryAsync(ServiceName, RecoveryResetPeriodDays, RecoveryRestartDelayMs, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            session.Log("SetServiceRecovery: selesai.");
            return ActionResult.Success;
        }
        catch (Exception ex)
        {
            session.Log($"SetServiceRecovery GAGAL: {ex}");
            return ActionResult.Failure;
        }
    }
}
