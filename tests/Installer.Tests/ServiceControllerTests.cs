using FluentAssertions;
using MonitoringKantor.Installer;
using MonitoringKantor.Installer.Implementation;
using Xunit;

namespace MonitoringKantor.Installer.Tests;

public class ServiceControllerTests
{
    private sealed class FakeRunner : IProcessRunner
    {
        private readonly Dictionary<string, CallRecord> _calls = new();
        public IReadOnlyDictionary<string, CallRecord> Calls => _calls;

        public Task<int> RunAsync(string fileName, string arguments, CancellationToken ct)
        {
            _calls[fileName] = new CallRecord(arguments, 0);
            return Task.FromResult(0);
        }
    }

    private sealed record CallRecord(string Args, int ExitCode);

    [Fact]
    public async Task CreateAsync_should_call_sc_create_with_expected_arguments()
    {
        var runner = new FakeRunner();
        var controller = new ServiceController(runner);

        await controller.CreateAsync("MonitoringKantorService", @"C:\Program Files\MonitoringKantor\MonitorService.exe", CancellationToken.None);

        runner.Calls["sc.exe"].Args.Should().Be("create MonitoringKantorService binPath= \"C:\\Program Files\\MonitoringKantor\\MonitorService.exe\" start= auto obj= LocalSystem errorcontrol= severe");
    }

    [Fact]
    public async Task SetRecoveryAsync_should_use_reset_and_restart()
    {
        var runner = new FakeRunner();
        var controller = new ServiceController(runner);

        await controller.SetRecoveryAsync("MonitoringKantorService", 1, 60000, CancellationToken.None);

        runner.Calls["sc.exe"].Args.Should().Be("failure MonitoringKantorService reset= 86400 actions= restart/60000");
    }

    [Fact]
    public async Task StartAsync_should_call_sc_start()
    {
        var runner = new FakeRunner();
        var controller = new ServiceController(runner);

        await controller.StartAsync("MonitoringKantorService", CancellationToken.None);

        runner.Calls["sc.exe"].Args.Should().Be("start MonitoringKantorService");
    }

    [Fact]
    public async Task StopAsync_should_call_sc_stop()
    {
        var runner = new FakeRunner();
        var controller = new ServiceController(runner);

        await controller.StopAsync("MonitoringKantorService", CancellationToken.None);

        runner.Calls["sc.exe"].Args.Should().Be("stop MonitoringKantorService");
    }

    [Fact]
    public async Task DeleteAsync_should_call_sc_delete()
    {
        var runner = new FakeRunner();
        var controller = new ServiceController(runner);

        await controller.DeleteAsync("MonitoringKantorService", CancellationToken.None);

        runner.Calls["sc.exe"].Args.Should().Be("delete MonitoringKantorService");
    }
}