using FluentAssertions;
using MonitoringKantor.Installer;
using MonitoringKantor.Installer.Implementation;
using Xunit;

namespace MonitoringKantor.Installer.Tests;

public class RegistryControllerTests
{
    private sealed class FakeRunner : IProcessRunner
    {
        public Dictionary<string, (string Args, int ExitCode)> Calls { get; } = new();

        public Task<int> RunAsync(string fileName, string arguments, CancellationToken ct)
        {
            Calls[$"{fileName}|{arguments}"] = (arguments, 0);
            return Task.FromResult(0);
        }
    }

    [Fact]
    public async Task WriteStringValueAsync_should_write_registry_value()
    {
        var runner = new FakeRunner();
        var registry = new RegistryController(runner);

        await registry.WriteStringValueAsync("HKEY_LOCAL_MACHINE", @"Software\Policies\Google\Chrome\ExtensionInstallForcelist", "1", "abc;https://example.com", CancellationToken.None);

        runner.Calls.Keys.Should().Contain("reg.exe|add \"HKLM\\Software\\Policies\\Google\\Chrome\\ExtensionInstallForcelist\" /v 1 /t REG_SZ /d \"abc;https://example.com\" /f");
    }

    [Fact]
    public async Task DeleteValueAsync_should_remove_registry_value()
    {
        var runner = new FakeRunner();
        var registry = new RegistryController(runner);

        await registry.DeleteValueAsync("HKEY_LOCAL_MACHINE", @"Software\Policies\Google\Chrome\ExtensionInstallForcelist", "1", CancellationToken.None);

        runner.Calls.Keys.Should().Contain("reg.exe|delete \"HKLM\\Software\\Policies\\Google\\Chrome\\ExtensionInstallForcelist\" /v 1 /f");
    }

    [Fact]
    public async Task DeleteKeyAsync_should_remove_registry_key()
    {
        var runner = new FakeRunner();
        var registry = new RegistryController(runner);

        await registry.DeleteKeyAsync("HKEY_LOCAL_MACHINE", @"Software\Policies\Google\Chrome\ExtensionInstallForcelist", CancellationToken.None);

        runner.Calls.Keys.Should().Contain("reg.exe|delete \"HKLM\\Software\\Policies\\Google\\Chrome\\ExtensionInstallForcelist\" /f");
    }
}