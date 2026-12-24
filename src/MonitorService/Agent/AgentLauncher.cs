using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MonitoringKantor.Service.Configuration;
using MonitoringKantor.Service.Session;

namespace MonitoringKantor.Service.Agent;

/// <summary>
/// Implementasi peluncuran MonitorAgent via CreateProcessAsUser di sesi pengguna.
/// Menggunakan P/Invoke Win32 untuk token, environment block, dan process creation.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class AgentLauncher : IAgentLauncher
{
    private readonly ILogger<AgentLauncher> _logger;
    private readonly ServiceOptions _serviceOptions;
    private readonly AgentLaunchOptions _launchOptions;
    private readonly string _baseDirectory;

    // Win32 constants
    private const int TOKEN_ASSIGN_PRIMARY = 0x0001;
    private const int TOKEN_DUPLICATE = 0x0002;
    private const int TOKEN_QUERY = 0x0008;
    private const int TOKEN_ADJUST_DEFAULT = 0x0080;
    private const int TOKEN_ADJUST_SESSIONID = 0x0100;
    private const int MAXIMUM_ALLOWED = 0x02000000;

    private const int CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const int CREATE_NO_WINDOW = 0x08000000;
    private const int CREATE_NEW_PROCESS_GROUP = 0x00000200;

    private const int SECURITY_MANDATORY_MEDIUM_RID = 0x00002000;

    private const uint CTRL_SHUTDOWN_EVENT = 0x0006;
    private const uint INFINITE = 0xFFFFFFFF;

    private const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int PROCESS_TERMINATE = 0x0001;
    private const int SYNCHRONIZE = 0x00100000;

    private const int STARTF_USESHOWWINDOW = 0x00000001;
    private const int STARTF_FORCEONFEEDBACK = 0x00000040;

    private const int PROC_THREAD_ATTRIBUTE_DESKTOP = 0x00020008; // winbase.h: ProcThreadAttributeValue(8, FALSE, TRUE, FALSE); 0x0002000A adalah JOB_LIST

    private const int ERROR_ACCESS_DENIED = 5;
    private const int ERROR_PRIVILEGE_NOT_HELD = 1314;
    private const int ERROR_FILE_NOT_FOUND = 2;
    private const int ERROR_PATH_NOT_FOUND = 3;

    // SafeHandle for process/thread handles
    private sealed class SafeProcessHandle : SafeHandle
    {
        public SafeProcessHandle() : base(nint.Zero, true) { }
        public SafeProcessHandle(nint handle) : base(handle, true) { }
        public override bool IsInvalid => handle == nint.Zero || handle == (nint)(-1);
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    private sealed class SafeTokenHandle : SafeHandle
    {
        public SafeTokenHandle() : base(nint.Zero, true) { }
        public SafeTokenHandle(nint handle) : base(handle, true) { }
        public override bool IsInvalid => handle == nint.Zero;
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    private sealed class SafeEnvironmentBlockHandle : SafeHandle
    {
        public SafeEnvironmentBlockHandle() : base(nint.Zero, true) { }
        public SafeEnvironmentBlockHandle(nint handle) : base(handle, true) { }
        public override bool IsInvalid => handle == nint.Zero;
        protected override bool ReleaseHandle()
        {
            if (handle != nint.Zero)
            {
                DestroyEnvironmentBlock(handle);
            }
            return true;
        }
    }

    // P/Invoke signatures
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUser(
        nint hToken,
        string? lpApplicationName,
        string lpCommandLine,
        nint lpProcessAttributes,
        nint lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        int dwCreationFlags,
        nint lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOEX lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("userenv.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateEnvironmentBlock(out nint lpEnvironment, nint hToken, [MarshalAs(UnmanagedType.Bool)] bool bInherit);

    [DllImport("userenv.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyEnvironmentBlock(nint lpEnvironment);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetTokenInformation(nint TokenHandle, int TokenInformationClass, nint TokenInformation, int TokenInformationLength);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(
        nint hExistingToken,
        int dwDesiredAccess,
        nint lpTokenAttributes,
        int ImpersonationLevel,
        int TokenType,
        out nint phNewToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(nint ProcessHandle, int DesiredAccess, out nint TokenHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GenerateConsoleCtrlEvent(uint dwCtrlEvent, uint dwProcessGroupId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(nint hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(nint hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int GetLastError();

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(
        nint lpAttributeList,
        int dwAttributeCount,
        int dwFlags,
        ref nint lpSize);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(
        nint lpAttributeList,
        int dwFlags,
        nint Attribute,
        nint lpValue,
        nint cbSize,
        nint lpPreviousValue,
        nint lpReturnSize);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern void DeleteProcThreadAttributeList(nint lpAttributeList);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllocateAndInitializeSid(
        ref SID_IDENTIFIER_AUTHORITY pIdentifierAuthority,
        byte nSubAuthorityCount,
        int nSubAuthority0, int nSubAuthority1, int nSubAuthority2,
        int nSubAuthority3, int nSubAuthority4, int nSubAuthority5,
        int nSubAuthority6, int nSubAuthority7,
        out nint pSid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern int GetLengthSid(nint pSid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern void FreeSid(nint pSid);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public nint lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public nint lpReserved2;
        public nint hStdInput;
        public nint hStdOutput;
        public nint hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public nint hProcess;
        public nint hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_IDENTIFIER_AUTHORITY
    {
        public byte Value0;
        public byte Value1;
        public byte Value2;
        public byte Value3;
        public byte Value4;
        public byte Value5;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_MANDATORY_LABEL
    {
        public nint Label;
        public int SidAttributes;
    }

    public AgentLauncher(
        ILogger<AgentLauncher> logger,
        IOptions<ServiceOptions> serviceOptions,
        IOptions<AgentLaunchOptions> launchOptions)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _serviceOptions = serviceOptions?.Value ?? throw new ArgumentNullException(nameof(serviceOptions));
        _launchOptions = launchOptions?.Value ?? throw new ArgumentNullException(nameof(launchOptions));
        // Resolve path relatif (AgentExePath, AgentWorkingDir) terhadap folder tempat
        // MonitorService.exe terinstal, bukan working directory proses (biasanya
        // C:\Windows\System32 untuk Windows Service).
        _baseDirectory = AppContext.BaseDirectory;
    }

    /// <inheritdoc />
    public Task<AgentProcessInfo> LaunchAgentAsync(SessionInfo sessionInfo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessionInfo);

        if (sessionInfo.UserToken == nint.Zero)
        {
            throw new ArgumentException("SessionInfo must have a valid UserToken (non-zero)", nameof(sessionInfo));
        }

        if (string.IsNullOrWhiteSpace(_serviceOptions.AgentExePath))
        {
            throw new InvalidOperationException("AgentExePath is not configured in ServiceOptions");
        }

        if (!File.Exists(ResolvePath(_serviceOptions.AgentExePath)))
        {
            var ex = new FileNotFoundException($"Agent executable not found: {_serviceOptions.AgentExePath}", _serviceOptions.AgentExePath);
            _logger.LogError(ex, "Agent executable not found at configured path. SID: {UserSid}, SessionId: {SessionId}", sessionInfo.UserSid, sessionInfo.SessionId);
            throw new InvalidOperationException($"Agent executable not found: {_serviceOptions.AgentExePath}", ex);
        }

        if (string.IsNullOrWhiteSpace(_serviceOptions.AgentWorkingDir))
        {
            throw new InvalidOperationException("AgentWorkingDir is not configured in ServiceOptions");
        }

        if (!Directory.Exists(ResolvePath(_serviceOptions.AgentWorkingDir)))
        {
            var ex = new DirectoryNotFoundException($"Agent working directory not found: {_serviceOptions.AgentWorkingDir}");
            _logger.LogError(ex, "Agent working directory not found. SID: {UserSid}, SessionId: {SessionId}", sessionInfo.UserSid, sessionInfo.SessionId);
            throw new InvalidOperationException($"Agent working directory not found: {_serviceOptions.AgentWorkingDir}", ex);
        }

        _logger.LogInformation("Launching Agent for user {UserName} (SID: {UserSid}, SessionId: {SessionId})", sessionInfo.UserName, sessionInfo.UserSid, sessionInfo.SessionId);

        var startupInfoEx = new STARTUPINFOEX();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var primaryToken = DuplicateTokenForLaunch(sessionInfo.UserToken);
            SetTokenIntegrityLevel(primaryToken.DangerousGetHandle());
            using var envBlock = CreateUserEnvironmentBlock(primaryToken.DangerousGetHandle());
            var commandLine = BuildCommandLine(sessionInfo.UserSid);
            startupInfoEx = CreateStartupInfoEx();
            var processInfo = CreateProcessAsUserWrapper(
                primaryToken.DangerousGetHandle(),
                commandLine,
                ResolvePath(_serviceOptions.AgentWorkingDir),
                envBlock.DangerousGetHandle(),
                ref startupInfoEx);

            var agentProcessInfo = AgentProcessInfo.Create(
                processInfo.dwProcessId,
                sessionInfo.SessionId,
                sessionInfo.UserSid,
                processInfo.hProcess);

            _logger.LogInformation("Successfully launched Agent (PID: {ProcessId}) for user {UserName} (SID: {UserSid})",
                processInfo.dwProcessId, sessionInfo.UserName, sessionInfo.UserSid);

            return Task.FromResult(agentProcessInfo);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Agent launch cancelled for user {UserName} (SID: {UserSid})", sessionInfo.UserName, sessionInfo.UserSid);
            throw;
        }
        catch (Exception ex) when (ex is not InvalidOperationException and not ArgumentException)
        {
            var win32Error = Marshal.GetLastWin32Error();
            _logger.LogError(ex, "Failed to launch Agent for user {UserName} (SID: {UserSid}, SessionId: {SessionId}). Win32 Error: {Win32Error}",
                sessionInfo.UserName, sessionInfo.UserSid, sessionInfo.SessionId, win32Error);
            throw new InvalidOperationException($"Failed to launch Agent for user {sessionInfo.UserName} (SID: {sessionInfo.UserSid}). Win32 Error: {win32Error}", ex);
        }
        finally
        {
            if (startupInfoEx.lpAttributeList != nint.Zero)
            {
                DeleteProcThreadAttributeList(startupInfoEx.lpAttributeList);
                Marshal.FreeHGlobal(startupInfoEx.lpAttributeList);
            }
        }
    }

    /// <inheritdoc />
    public Task<bool> StopAgentAsync(AgentProcessInfo processInfo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(processInfo);

        if (processInfo.ProcessHandle == nint.Zero)
        {
            _logger.LogWarning("StopAgentAsync called with zero process handle for PID {ProcessId}", processInfo.ProcessId);
            return Task.FromResult(false);
        }

        _logger.LogInformation("Requesting graceful shutdown for Agent (PID: {ProcessId}, SID: {UserSid})", processInfo.ProcessId, processInfo.UserSid);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var success = GenerateConsoleCtrlEvent(CTRL_SHUTDOWN_EVENT, (uint)processInfo.ProcessId);

            if (!success)
            {
                var error = Marshal.GetLastWin32Error();
                _logger.LogWarning("GenerateConsoleCtrlEvent failed for PID {ProcessId} (Error: {Error}). Will try TerminateProcess.",
                    processInfo.ProcessId, error);
            }
            else
            {
                _logger.LogDebug("CTRL_SHUTDOWN_EVENT sent to PID {ProcessId}", processInfo.ProcessId);
            }

            var timeoutMs = _launchOptions.ProcessStartTimeoutMs;
            var waitResult = WaitForSingleObject(processInfo.ProcessHandle, (uint)timeoutMs);

            if (waitResult == 0)
            {
                GetExitCodeProcess(processInfo.ProcessHandle, out var exitCode);
                processInfo.HasExited = true;
                processInfo.ExitCode = (int)exitCode;
                _logger.LogInformation("Agent (PID: {ProcessId}) exited gracefully with code {ExitCode}", processInfo.ProcessId, exitCode);
                return Task.FromResult(true);
            }
            else if (waitResult == 0x00000102)
            {
                _logger.LogWarning("Agent (PID: {ProcessId}) did not exit within {TimeoutMs}ms, forcing termination", processInfo.ProcessId, timeoutMs);
            }
            else
            {
                var error = Marshal.GetLastWin32Error();
                _logger.LogWarning("WaitForSingleObject failed for PID {ProcessId} (Error: {Error}), forcing termination", processInfo.ProcessId, error);
            }

            if (TerminateProcess(processInfo.ProcessHandle, 0xFFFFFFFF))
            {
                WaitForSingleObject(processInfo.ProcessHandle, 1000);
                GetExitCodeProcess(processInfo.ProcessHandle, out var exitCode);
                processInfo.HasExited = true;
                processInfo.ExitCode = (int)exitCode;
                _logger.LogWarning("Agent (PID: {ProcessId}) forcefully terminated with exit code {ExitCode}", processInfo.ProcessId, exitCode);
                return Task.FromResult(false);
            }
            else
            {
                var error = Marshal.GetLastWin32Error();
                _logger.LogError("TerminateProcess failed for PID {ProcessId} (Error: {Error})", processInfo.ProcessId, error);
                throw new InvalidOperationException($"Failed to terminate Agent process {processInfo.ProcessId}. Win32 Error: {error}");
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("StopAgentAsync cancelled for PID {ProcessId}", processInfo.ProcessId);
            throw;
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            _logger.LogError(ex, "Error stopping Agent (PID: {ProcessId})", processInfo.ProcessId);
            throw new InvalidOperationException($"Error stopping Agent process {processInfo.ProcessId}", ex);
        }
    }

    /// <inheritdoc />
    public bool IsProcessAlive(AgentProcessInfo processInfo)
    {
        ArgumentNullException.ThrowIfNull(processInfo);

        if (processInfo.ProcessHandle == nint.Zero)
        {
            return false;
        }

        if (processInfo.HasExited)
        {
            return false;
        }

        if (GetExitCodeProcess(processInfo.ProcessHandle, out var exitCode))
        {
            if (exitCode == 259)
            {
                return true;
            }
            else
            {
                processInfo.HasExited = true;
                processInfo.ExitCode = (int)exitCode;
                return false;
            }
        }

        var error = Marshal.GetLastWin32Error();
        if (error == ERROR_ACCESS_DENIED || error == 6)
        {
            _logger.LogDebug("Cannot query process {ProcessId} (Error: {Error}), assuming exited", processInfo.ProcessId, error);
            processInfo.HasExited = true;
            return false;
        }

        _logger.LogWarning("GetExitCodeProcess failed for PID {ProcessId} (Error: {Error})", processInfo.ProcessId, error);
        return false;
    }

    #region Private Helper Methods

    private SafeTokenHandle DuplicateTokenForLaunch(nint userToken)
    {
        // Token dari WTSQueryUserToken sudah merupakan primary token sesi user.
        // Langsung duplikasi tanpa OpenProcessToken (yang mengharapkan process handle,
        // bukan token handle — pemanggilan itu gagal dengan ERROR_INVALID_HANDLE).
        if (userToken == nint.Zero)
        {
            throw new InvalidOperationException("User token is null (WTSQueryUserToken returned zero handle).");
        }

        if (!DuplicateTokenEx(
                userToken,
                MAXIMUM_ALLOWED,
                nint.Zero,
                2, // SecurityImpersonation
                1, // TokenPrimary
                out var newTokenHandle))
        {
            var error = Marshal.GetLastWin32Error();
            throw new InvalidOperationException($"DuplicateTokenEx failed. Win32 Error: {error}");
        }

        return new SafeTokenHandle(newTokenHandle);
    }

    private void SetTokenIntegrityLevel(nint tokenHandle)
    {
        var sidAuthority = new SID_IDENTIFIER_AUTHORITY { Value5 = 16 };
        if (!AllocateAndInitializeSid(ref sidAuthority, 1, SECURITY_MANDATORY_MEDIUM_RID, 0, 0, 0, 0, 0, 0, 0, out var pSid))
        {
            var error = Marshal.GetLastWin32Error();
            throw new InvalidOperationException($"AllocateAndInitializeSid failed for Medium integrity. Win32 Error: {error}");
        }

        try
        {
            var mandatoryLabel = new TOKEN_MANDATORY_LABEL
            {
                Label = pSid,
                SidAttributes = 0x00000020
            };

            var labelSize = Marshal.SizeOf<TOKEN_MANDATORY_LABEL>();
            var pLabel = Marshal.AllocHGlobal(labelSize);
            try
            {
                Marshal.StructureToPtr(mandatoryLabel, pLabel, false);

                if (!SetTokenInformation(tokenHandle, 25, pLabel, labelSize + GetLengthSid(pSid)))
                {
                    var error = Marshal.GetLastWin32Error();
                    _logger.LogWarning("SetTokenInformation(TokenIntegrityLevel) failed. Win32 Error: {Error}. Continuing with default integrity.", error);
                }
                else
                {
                    _logger.LogDebug("Set token integrity level to Medium for token");
                }
            }
            finally
            {
                Marshal.FreeHGlobal(pLabel);
            }
        }
        finally
        {
            FreeSid(pSid);
        }
    }

    private SafeEnvironmentBlockHandle CreateUserEnvironmentBlock(nint tokenHandle)
    {
        if (!CreateEnvironmentBlock(out var envBlock, tokenHandle, false))
        {
            var error = Marshal.GetLastWin32Error();
            throw new InvalidOperationException($"CreateEnvironmentBlock failed. Win32 Error: {error}");
        }

        return new SafeEnvironmentBlockHandle(envBlock);
    }

    private string BuildCommandLine(string userSid)
    {
        var exeName = Path.GetFileName(ResolvePath(_serviceOptions.AgentExePath));
        var args = _launchOptions.AdditionalArguments?.Trim();

        if (!string.IsNullOrWhiteSpace(args))
        {
            args = args.Replace("{SID}", userSid, StringComparison.OrdinalIgnoreCase);
            return "\"" + exeName + "\" " + args;
        }

        return "\"" + exeName + "\"";
    }

    private STARTUPINFOEX CreateStartupInfoEx()
    {
        var startupInfoEx = new STARTUPINFOEX();
        startupInfoEx.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
        startupInfoEx.StartupInfo.dwFlags = STARTF_USESHOWWINDOW | STARTF_FORCEONFEEDBACK;
        startupInfoEx.StartupInfo.wShowWindow = 0;

        var attributeCount = 1;
        nint size = 0;
        if (!InitializeProcThreadAttributeList(nint.Zero, attributeCount, 0, ref size))
        {
            var error = Marshal.GetLastWin32Error();
            // Error 122 (ERROR_INSUFFICIENT_BUFFER) is EXPECTED here: querying with a
            // null list fails by design and `size` now holds the required buffer size.
            if (error != 122)
                throw new InvalidOperationException($"InitializeProcThreadAttributeList (query size) failed. Win32 Error: {error}");
        }

        var attributeList = Marshal.AllocHGlobal((int)size);
        try
        {
            if (!InitializeProcThreadAttributeList(attributeList, attributeCount, 0, ref size))
            {
                var error = Marshal.GetLastWin32Error();
                throw new InvalidOperationException($"InitializeProcThreadAttributeList (init) failed. Win32 Error: {error}");
            }

            var desktop = "WinSta0\\Default";
            var desktopPtr = Marshal.StringToHGlobalUni(desktop);
            try
            {
                if (!UpdateProcThreadAttribute(
                        attributeList,
                        0,
                        (nint)PROC_THREAD_ATTRIBUTE_DESKTOP,
                        desktopPtr,
                        (nint)(desktop.Length * 2 + 2),
                        nint.Zero,
                        nint.Zero))
                {
                    var error = Marshal.GetLastWin32Error();
                    throw new InvalidOperationException($"UpdateProcThreadAttribute (desktop) failed. Win32 Error: {error}");
                }

                startupInfoEx.lpAttributeList = attributeList;
                attributeList = nint.Zero;
            }
            finally
            {
                if (desktopPtr != nint.Zero)
                {
                    Marshal.FreeHGlobal(desktopPtr);
                }
            }
        }
        finally
        {
            if (attributeList != nint.Zero)
            {
                DeleteProcThreadAttributeList(attributeList);
                Marshal.FreeHGlobal(attributeList);
            }
        }

        return startupInfoEx;
    }

    private PROCESS_INFORMATION CreateProcessAsUserWrapper(
        nint tokenHandle,
        string commandLine,
        string workingDirectory,
        nint environmentBlock,
        ref STARTUPINFOEX startupInfoEx)
    {
        var creationFlags = CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP;

        var resolvedExePath = ResolvePath(_serviceOptions.AgentExePath);
        var fullCommandLine = "\"" + resolvedExePath + "\"";
        if (!string.IsNullOrWhiteSpace(_launchOptions.AdditionalArguments))
        {
            fullCommandLine += " " + _launchOptions.AdditionalArguments.Replace("{SID}", "", StringComparison.OrdinalIgnoreCase).Trim();
        }

        if (!CreateProcessAsUser(
                tokenHandle,
                null,
                fullCommandLine,
                nint.Zero,
                nint.Zero,
                false,
                creationFlags,
                environmentBlock,
                workingDirectory,
                ref startupInfoEx,
                out var processInfo))
        {
            var error = Marshal.GetLastWin32Error();
            var errorMsg = error switch
            {
                ERROR_ACCESS_DENIED => "Access denied. Service may lack SeAssignPrimaryTokenPrivilege or SeIncreaseQuotaPrivilege.",
                ERROR_PRIVILEGE_NOT_HELD => "Required privilege not held (SeAssignPrimaryTokenPrivilege or SeIncreaseQuotaPrivilege).",
                ERROR_FILE_NOT_FOUND => "Agent executable not found: " + _serviceOptions.AgentExePath,
                ERROR_PATH_NOT_FOUND => "Path not found: " + _serviceOptions.AgentExePath + " or working directory",
                _ => "CreateProcessAsUser failed with Win32 Error: " + error
            };

            _logger.LogError("CreateProcessAsUser failed: {ErrorMsg} (Error: {Error})", errorMsg, error);
            throw new InvalidOperationException(errorMsg);
        }

        if (processInfo.hThread != nint.Zero)
        {
            CloseHandle(processInfo.hThread);
        }

        return processInfo;
    }

    /// <summary>
    /// Meng-resolve path konfigurasi agar path relatif (mis. "MonitorAgent.exe" atau ".")
    /// dicari terhadap folder instalasi <see cref="AppContext.BaseDirectory"/> (tempat
    /// MonitorService.exe berada), bukan working directory proses (biasanya
    /// C:\Windows\System32 untuk Windows Service). Path absolut dihormati apa adanya.
    /// </summary>
    private string ResolvePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;
        if (Path.IsPathRooted(path))
            return path;
        // Deteksi Windows absolute path (drive letter, e.g. "C:\...") juga di non-Windows,
        // agar path absolut dari konfigurasi Windows tidak dianggap relatif.
        if (path.Length >= 2 && path[1] == ':' && char.IsLetter(path[0]))
            return path;
        // "." merujuk ke base directory itu sendiri; kembalikan apa adanya
        // agar tidak ada perbedaan trailing separator.
        if (path.Trim() == ".")
            return _baseDirectory;
        return Path.GetFullPath(Path.Combine(_baseDirectory, path));
    }

    #endregion
}

