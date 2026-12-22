using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Options;
using MonitoringKantor.Service.Agent;
using MonitoringKantor.Service.Configuration;
using MonitoringKantor.Service.Session;
using MonitoringKantor.Service.Tests.Fakes;
using Xunit;

namespace MonitoringKantor.Service.Tests;

/// <summary>
/// Unit tests for IAgentLauncher using FakeAgentLauncher.
/// Tests launch with correct token/environment/working dir/command line; failure cases.
/// </summary>
public class AgentLauncherTests
{
    private readonly FakeAgentLauncher _launcher;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);

    public AgentLauncherTests()
    {
        _launcher = new FakeAgentLauncher();
    }

    [Fact]
    public async Task LaunchAgentAsync_WithValidSessionInfo_ReturnsProcessInfo()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", userToken: (nint)0x1234);

        var result = await _launcher.LaunchAgentAsync(session);

        result.Should().NotBeNull();
        result.ProcessId.Should().BeGreaterThan(0);
        result.SessionId.Should().Be(1);
        result.UserSid.Should().Be("S-1-5-21-123");
        result.ProcessHandle.Should().NotBe(nint.Zero);
        result.HasExited.Should().BeFalse();
        result.RestartCount.Should().Be(0);
    }

    [Fact]
    public async Task LaunchAgentAsync_WithZeroUserToken_ThrowsArgumentException()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", userToken: nint.Zero);

        var act = async () => await _launcher.LaunchAgentAsync(session);

        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*UserToken*");
    }

    [Fact]
    public async Task LaunchAgentAsync_WithFailureConfig_ThrowsInvalidOperationException()
    {
        _launcher.ShouldFailLaunch = true;
        _launcher.LaunchFailureMessage = "Access denied";
        _launcher.LaunchFailureErrorCode = 5;

        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", userToken: (nint)0x1234);

        var act = async () => await _launcher.LaunchAgentAsync(session);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Access denied");
    }

    [Fact]
    public async Task LaunchAgentAsync_MultipleLaunches_ReturnsDifferentPids()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", userToken: (nint)0x1234);

        var result1 = await _launcher.LaunchAgentAsync(session);
        var result2 = await _launcher.LaunchAgentAsync(session);

        result1.ProcessId.Should().NotBe(result2.ProcessId);
    }

    [Fact]
    public async Task StopAgentAsync_GracefulStop_ReturnsTrue()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", userToken: (nint)0x1234);
        var processInfo = await _launcher.LaunchAgentAsync(session);

        var result = await _launcher.StopAgentAsync(processInfo);

        result.Should().BeTrue();
        _launcher.IsProcessAlive(processInfo).Should().BeFalse();
    }

    [Fact]
    public async Task StopAgentAsync_NonExistentProcess_ReturnsFalse()
    {
        var processInfo = AgentProcessInfo.Create(9999, 1, "S-1-5-21-123", nint.Zero);

        var result = await _launcher.StopAgentAsync(processInfo);

        result.Should().BeFalse();
    }

    [Fact]
    public async Task IsProcessAlive_AliveProcess_ReturnsTrue()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", userToken: (nint)0x1234);
        var processInfo = await _launcher.LaunchAgentAsync(session);

        _launcher.IsProcessAlive(processInfo).Should().BeTrue();
    }

    [Fact]
    public async Task IsProcessAlive_ExitedProcess_ReturnsFalse()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", userToken: (nint)0x1234);
        var processInfo = await _launcher.LaunchAgentAsync(session);

        _launcher.SimulateProcessCrash(processInfo.ProcessId);

        _launcher.IsProcessAlive(processInfo).Should().BeFalse();
    }

    [Fact]
    public async Task SimulateProcessCrash_MarksProcessAsExited()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", userToken: (nint)0x1234);
        var processInfo = await _launcher.LaunchAgentAsync(session);

        _launcher.SimulateProcessCrash(processInfo.ProcessId, -1);

        _launcher.IsProcessAlive(processInfo).Should().BeFalse();
        _launcher.LaunchedProcesses[processInfo.ProcessId].ExitCode.Should().Be(-1);
    }

    [Fact]
    public async Task SimulateProcessHang_KeepsProcessAsAlive()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", userToken: (nint)0x1234);
        var processInfo = await _launcher.LaunchAgentAsync(session);

        _launcher.SimulateProcessHang(processInfo.ProcessId);

        _launcher.IsProcessAlive(processInfo).Should().BeTrue();
    }

    [Fact]
    public async Task Reset_ClearsAllState()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", userToken: (nint)0x1234);
        await _launcher.LaunchAgentAsync(session);
        _launcher.ShouldFailLaunch = true;

        _launcher.Reset();

        _launcher.LaunchedProcesses.Should().BeEmpty();
        _launcher.ShouldFailLaunch.Should().BeFalse();
    }

    [Fact]
    public async Task LaunchAgentAsync_RespectsCancellationToken()
    {
        _launcher.LaunchDelay = TimeSpan.FromMilliseconds(100);
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", userToken: (nint)0x1234);
        var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = async () => await _launcher.LaunchAgentAsync(session, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void ResolvePath_RelativeAgentExePath_ResolvesToAppBaseDirectory()
    {
        var options = new ServiceOptions { AgentExePath = "MonitorAgent.exe", AgentWorkingDir = "." };
        var launcher = CreateAgentLauncher(options);

        var resolvePath = typeof(AgentLauncher).GetMethod("ResolvePath", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var result = (string?)resolvePath.Invoke(launcher, new object[] { "MonitorAgent.exe" });

        result.Should().Be(Path.Combine(AppContext.BaseDirectory, "MonitorAgent.exe"));
    }

    [Fact]
    public void ResolvePath_RelativeAgentWorkingDir_ResolvesToAppBaseDirectory()
    {
        var options = new ServiceOptions { AgentExePath = "MonitorAgent.exe", AgentWorkingDir = "." };
        var launcher = CreateAgentLauncher(options);

        var resolvePath = typeof(AgentLauncher).GetMethod("ResolvePath", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var result = (string?)resolvePath.Invoke(launcher, new object[] { "." });

        result.Should().Be(AppContext.BaseDirectory);
    }

    [Fact]
    public void ResolvePath_AbsolutePath_Unchanged()
    {
        var options = new ServiceOptions { AgentExePath = @"C:\Program Files\MonitoringKantor\MonitorAgent.exe", AgentWorkingDir = @"C:\Program Files\MonitoringKantor" };
        var launcher = CreateAgentLauncher(options);

        var resolvePath = typeof(AgentLauncher).GetMethod("ResolvePath", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var result = (string?)resolvePath.Invoke(launcher, new object[] { @"C:\Program Files\MonitoringKantor\MonitorAgent.exe" });

        result.Should().Be(@"C:\Program Files\MonitoringKantor\MonitorAgent.exe");
    }

    /// <summary>
    /// Zero token harus dilempar InvalidOperationException sebelum memanggil Win32 API,
    /// tidak biarkan handle nol masuk ke DuplicateTokenEx.
    /// </summary>
    [Fact]
    public void DuplicateTokenForLaunch_ZeroToken_ThrowsInvalidOperationException()
    {
        var launcher = CreateAgentLauncher(new ServiceOptions { AgentExePath = "MonitorAgent.exe", AgentWorkingDir = "." });

        var duplicateTokenForLaunch = typeof(AgentLauncher).GetMethod("DuplicateTokenForLaunch", BindingFlags.NonPublic | BindingFlags.Instance)!;

        var act = () => duplicateTokenForLaunch.Invoke(launcher, new object[] { nint.Zero });

        act.Should().Throw<TargetInvocationException>()
            .WithInnerException<InvalidOperationException>()
            .Which.Message.Should().Contain("User token");
    }

    /// <summary>
    /// Windows-only: token dari WTSQueryUserToken sudah merupakan primary token sesi user,
    /// langsung dapat diduplikasi tanpa OpenProcessToken.
    /// </summary>
    [Fact]
    [SupportedOSPlatform("windows")]
    public void DuplicateTokenForLaunch_ValidToken_DuplicatesWithoutOpenProcessToken_OnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;

        var activeConsoleId = WtsApi.WTSGetActiveConsoleSessionId();
        if (activeConsoleId == 0) return; // Tidak ada console session aktif di environment uji

        if (!WtsApi.WTSQueryUserToken(activeConsoleId, out var userToken) || userToken == nint.Zero)
            return; // Tidak bisa mendapatkan token untuk pengujian

        try
        {
            var launcher = CreateAgentLauncher(new ServiceOptions { AgentExePath = "MonitorAgent.exe", AgentWorkingDir = "." });

            var duplicateTokenForLaunch = typeof(AgentLauncher).GetMethod("DuplicateTokenForLaunch", BindingFlags.NonPublic | BindingFlags.Instance)!;

            using var result = (SafeHandle)duplicateTokenForLaunch.Invoke(launcher, new object[] { userToken })!;

            result.DangerousGetHandle().Should().NotBe(nint.Zero);
            result.IsInvalid.Should().BeFalse();
        }
        finally
        {
            CloseHandle(userToken);
        }
    }

    private static AgentLauncher CreateAgentLauncher(ServiceOptions options)
    {
        // AgentLauncher khusus Windows; helper ini hanya dipakai test Windows.
#pragma warning disable CA1416
        return new AgentLauncher(
            new FakeLogger<AgentLauncher>(),
            Options.Create(options),
            Options.Create(new AgentLaunchOptions()));
#pragma warning restore CA1416
    }

    private static SessionInfo CreateTestSession(int sessionId, string userSid, string userName, nint userToken = 0)
        => SessionInfo.Create(sessionId, userSid, userName, SessionState.Active, true, DateTime.UtcNow, userToken);
}