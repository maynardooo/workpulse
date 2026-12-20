using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WorkPulse.Service.Configuration;
using WorkPulse.Service.Session;

namespace WorkPulse.Service.Agent;

/// <summary>
/// Implementasi <see cref="IAgentLauncher"/> yang meluncurkan WorkPulseAgent.exe
/// di sesi pengguna via CreateProcessAsUser.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AgentLauncher : IAgentLauncher
{
    private readonly ILogger<AgentLauncher> _logger;
    private readonly ServiceOptions _serviceOptions;
    private readonly AgentLaunchOptions _launchOptions;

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

    private const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int PROCESS_TERMINATE = 0x0001;
    private const int SYNCHRONIZE = 0x00100000;

    private const int STARTF_USESHOWWINDOW = 0x00000001;
    private const int STARTF_FORCEONFEEDBACK = 0x00000040;

    private const int ERROR_ACCESS_DENIED = 5;
    private const int ERROR_PRIVILEGE_NOT_HELD = 1314;
    private const int ERROR_FILE_NOT_FOUND = 2;
    private const int ERROR_PATH_NOT_FOUND = 3;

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

    public AgentLauncher(
        ILogger<AgentLauncher> logger,
        IOptions<ServiceOptions> serviceOptions,
        IOptions<AgentLaunchOptions> launchOptions)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _serviceOptions = serviceOptions?.Value ?? throw new ArgumentNullException(nameof(serviceOptions));
        _launchOptions = launchOptions?.Value ?? throw new ArgumentNullException(nameof(launchOptions));
    }

    public async Task<AgentProcessInfo> LaunchAgentAsync(SessionInfo sessionInfo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessionInfo);

        if (sessionInfo.UserToken == nint.Zero)
            throw new ArgumentException("User token tidak valid.", nameof(sessionInfo));

        if (string.IsNullOrWhiteSpace(_serviceOptions.AgentExePath))
            throw new InvalidOperationException("AgentExePath tidak dikonfigurasi.");

        var exePath = ResolvePath(_serviceOptions.AgentExePath);
        if (!File.Exists(exePath))
            throw new FileNotFoundException($"Agent executable tidak ditemukan: {exePath}", exePath);

        if (string.IsNullOrWhiteSpace(_serviceOptions.AgentWorkingDir))
            throw new InvalidOperationException("AgentWorkingDir tidak dikonfigurasi.");

        var workingDir = ResolvePath(_serviceOptions.AgentWorkingDir);
        if (!Directory.Exists(workingDir))
            throw new DirectoryNotFoundException($"Working directory tidak ditemukan: {workingDir}");

        _logger.LogInformation("Meluncurkan Agent untuk user {UserName} (SID: {UserSid}, SessionId: {SessionId})",
            sessionInfo.UserName, sessionInfo.UserSid, sessionInfo.SessionId);

        var si = new STARTUPINFOEX();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var primaryToken = DuplicateTokenForLaunch(sessionInfo.UserToken);
            SetTokenIntegrityLevel(primaryToken.DangerousGetHandle());
            using var envBlock = CreateUserEnvironmentBlock(primaryToken.DangerousGetHandle());
            var cmdLine = BuildCommandLine(sessionInfo.UserSid);
            si = CreateStartupInfoEx();
            var pi = CreateProcessAsUserWrapper(
                primaryToken.DangerousGetHandle(), cmdLine, workingDir,
                envBlock.DangerousGetHandle(), ref si);

            var info = AgentProcessInfo.Create(pi.dwProcessId, sessionInfo.SessionId,
                sessionInfo.UserSid, pi.hProcess);

            _logger.LogInformation("Agent berhasil diluncurkan (PID: {Pid}) untuk {UserName}",
                pi.dwProcessId, sessionInfo.UserName);

            return info;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Peluncuran Agent dibatalkan untuk {UserName}", sessionInfo.UserName);
            throw;
        }
        catch (Exception ex) when (ex is not InvalidOperationException and not ArgumentException)
        {
            var err = Marshal.GetLastWin32Error();
            _logger.LogError(ex, "Gagal meluncurkan Agent untuk {UserName}. Win32 Error: {Err}",
                sessionInfo.UserName, err);
            throw new InvalidOperationException($"Gagal meluncurkan Agent. Win32 Error: {err}", ex);
        }
        finally
        {
            if (si.lpAttributeList != nint.Zero)
            {
                DeleteProcThreadAttributeList(si.lpAttributeList);
                Marshal.FreeHGlobal(si.lpAttributeList);
            }
        }
    }

    public async Task<bool> StopAgentAsync(AgentProcessInfo processInfo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(processInfo);

        if (processInfo.ProcessHandle == nint.Zero)
        {
            _logger.LogWarning("StopAgentAsync dipanggil dengan handle proses nol untuk PID {Pid}",
                processInfo.ProcessId);
            return false;
        }

        _logger.LogInformation("Meminta shutdown graceful untuk Agent (PID: {Pid}, SID: {UserSid})",
            processInfo.ProcessId, processInfo.UserSid);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var success = GenerateConsoleCtrlEvent(CTRL_SHUTDOWN_EVENT, (uint)processInfo.ProcessId);

            if (!success)
            {
                var error = Marshal.GetLastWin32Error();
                _logger.LogWarning("GenerateConsoleCtrlEvent gagal untuk PID {Pid} (Error: {Error}). Akan mencoba TerminateProcess.",
                    processInfo.ProcessId, error);
            }
            else
            {
                _logger.LogDebug("CTRL_SHUTDOWN_EVENT terkirim ke PID {Pid}", processInfo.ProcessId);
            }

            var timeoutMs = 10000;
            var waitResult = WaitForSingleObject(processInfo.ProcessHandle, (uint)timeoutMs);

            if (waitResult == 0)
            {
                GetExitCodeProcess(processInfo.ProcessHandle, out var exitCode);
                processInfo.HasExited = true;
                processInfo.ExitCode = (int)exitCode;
                _logger.LogInformation("Agent (PID: {Pid}) keluar graceful dengan kode {ExitCode}",
                    processInfo.ProcessId, exitCode);
                return true;
            }
            else if (waitResult == 0x00000102)
            {
                _logger.LogWarning("Agent (PID: {Pid}) tidak keluar dalam {Timeout}ms, memaksa terminasi",
                    processInfo.ProcessId, timeoutMs);
            }
            else
            {
                var error = Marshal.GetLastWin32Error();
                _logger.LogWarning("WaitForSingleObject gagal untuk PID {Pid} (Error: {Error}), memaksa terminasi",
                    processInfo.ProcessId, error);
            }

            if (TerminateProcess(processInfo.ProcessHandle, 0xFFFFFFFF))
            {
                WaitForSingleObject(processInfo.ProcessHandle, 1000);
                GetExitCodeProcess(processInfo.ProcessHandle, out var exitCode);
                processInfo.HasExited = true;
                processInfo.ExitCode = (int)exitCode;
                _logger.LogWarning("Agent (PID: {Pid}) dipaksa terminasi dengan kode {ExitCode}",
                    processInfo.ProcessId, exitCode);
                return false;
            }
            else
            {
                var error = Marshal.GetLastWin32Error();
                _logger.LogError("TerminateProcess gagal untuk PID {Pid} (Error: {Error})",
                    processInfo.ProcessId, error);
                throw new InvalidOperationException($"Gagal mematikan proses Agent {processInfo.ProcessId}. Win32 Error: {error}");
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("StopAgentAsync dibatalkan untuk PID {Pid}", processInfo.ProcessId);
            throw;
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            _logger.LogError(ex, "Error saat menghentikan Agent (PID: {Pid})", processInfo.ProcessId);
            throw new InvalidOperationException($"Error saat menghentikan proses Agent {processInfo.ProcessId}", ex);
        }
    }

    public bool IsProcessAlive(AgentProcessInfo processInfo)
    {
        ArgumentNullException.ThrowIfNull(processInfo);

        if (processInfo.ProcessHandle == nint.Zero)
            return false;

        if (processInfo.HasExited)
            return false;

        if (GetExitCodeProcess(processInfo.ProcessHandle, out var exitCode))
        {
            if (exitCode == 259) // STILL_ACTIVE
                return true;
            else
            {
                processInfo.HasExited = true;
                processInfo.ExitCode = (int)exitCode;
                return false;
            }
        }

        var error = Marshal.GetLastWin32Error();
        if (error == ERROR_ACCESS_DENIED || error == 6) // ERROR_INVALID_HANDLE
        {
            _logger.LogDebug("Tidak dapat query proses {Pid} (Error: {Error}), asumsikan telah keluar",
                processInfo.ProcessId, error);
            processInfo.HasExited = true;
            return false;
        }

        _logger.LogWarning("GetExitCodeProcess gagal untuk PID {Pid} (Error: {Error})",
            processInfo.ProcessId, error);
        return false;
    }

    private SafeTokenHandle DuplicateTokenForLaunch(nint userToken)
    {
        if (userToken == nint.Zero)
            throw new InvalidOperationException("User token nol (WTSQueryUserToken mengembalikan handle nol).");

        if (!DuplicateTokenEx(
                userToken,
                MAXIMUM_ALLOWED,
                nint.Zero,
                2, // SecurityImpersonation
                1, // TokenPrimary
                out var newTokenHandle))
        {
            var err = Marshal.GetLastWin32Error();
            throw new InvalidOperationException($"DuplicateTokenEx gagal. Win32 Error: {err}");
        }

        return new SafeTokenHandle(newTokenHandle);
    }

    private void SetTokenIntegrityLevel(nint tokenHandle)
    {
        var sidAuthority = new SID_IDENTIFIER_AUTHORITY { Value5 = 16 };
        if (!AllocateAndInitializeSid(ref sidAuthority, 1, SECURITY_MANDATORY_MEDIUM_RID,
            0, 0, 0, 0, 0, 0, 0, out var pSid))
        {
            var err = Marshal.GetLastWin32Error();
            throw new InvalidOperationException($"AllocateAndInitializeSid gagal untuk Medium integrity. Win32 Error: {err}");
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
                    var err = Marshal.GetLastWin32Error();
                    _logger.LogWarning("SetTokenInformation(TokenIntegrityLevel) gagal. Win32 Error: {Error}. Lanjutkan dengan integritas default.", err);
                }
                else
                {
                    _logger.LogDebug("Set token integrity level ke Medium");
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
            var err = Marshal.GetLastWin32Error();
            throw new InvalidOperationException($"CreateEnvironmentBlock gagal. Win32 Error: {err}");
        }

        return new SafeEnvironmentBlockHandle(envBlock);
    }

    private string BuildCommandLine(string userSid)
    {
        var exeName = Path.GetFileName(ResolvePath(_serviceOptions.AgentExePath));
        var args = _launchOptions.ExtraArgs?.Trim();

        if (!string.IsNullOrWhiteSpace(args))
        {
            args = args.Replace("{SID}", userSid, StringComparison.OrdinalIgnoreCase);
            return "\"" + exeName + "\" " + args;
        }

        return "\"" + exeName + "\"";
    }

    private STARTUPINFOEX CreateStartupInfoEx()
    {
        var si = new STARTUPINFOEX();
        si.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
        si.StartupInfo.dwFlags = STARTF_USESHOWWINDOW | STARTF_FORCEONFEEDBACK;
        si.StartupInfo.wShowWindow = 0;

        var attributeCount = 1;
        nint size = 0;
        if (!InitializeProcThreadAttributeList(nint.Zero, attributeCount, 0, ref size))
        {
            var err = Marshal.GetLastWin32Error();
            if (err != 122)
                throw new InvalidOperationException($"InitializeProcThreadAttributeList (query size) gagal. Win32 Error: {err}");
        }

        var attributeList = Marshal.AllocHGlobal((int)size);
        try
        {
            if (!InitializeProcThreadAttributeList(attributeList, attributeCount, 0, ref size))
            {
                var err = Marshal.GetLastWin32Error();
                throw new InvalidOperationException($"InitializeProcThreadAttributeList (init) gagal. Win32 Error: {err}");
            }

            var desktop = "WinSta0\\Default";
            var desktopPtr = Marshal.StringToHGlobalUni(desktop);
            try
            {
                if (!UpdateProcThreadAttribute(
                        attributeList,
                        0,
                        (nint)0x00020008, // PROC_THREAD_ATTRIBUTE_DESKTOP
                        desktopPtr,
                        (nint)(desktop.Length * 2 + 2),
                        nint.Zero,
                        nint.Zero))
                {
                    var err = Marshal.GetLastWin32Error();
                    throw new InvalidOperationException($"UpdateProcThreadAttribute (desktop) gagal. Win32 Error: {err}");
                }

                si.lpAttributeList = attributeList;
                attributeList = nint.Zero;
            }
            finally
            {
                if (desktopPtr != nint.Zero)
                    Marshal.FreeHGlobal(desktopPtr);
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

        return si;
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
        var fullCmdLine = "\"" + resolvedExePath + "\"";
        if (!string.IsNullOrWhiteSpace(_launchOptions.ExtraArgs))
        {
            fullCmdLine += " " + _launchOptions.ExtraArgs.Replace("{SID}", "",
                StringComparison.OrdinalIgnoreCase).Trim();
        }

        if (!CreateProcessAsUser(
                tokenHandle,
                null,
                fullCmdLine,
                nint.Zero,
                nint.Zero,
                false,
                creationFlags,
                environmentBlock,
                workingDirectory,
                ref startupInfoEx,
                out var processInfo))
        {
            var err = Marshal.GetLastWin32Error();
            var errorMsg = err switch
            {
                ERROR_ACCESS_DENIED => "Akses ditolak. Service mungkin tidak memiliki SeAssignPrimaryTokenPrivilege atau SeIncreaseQuotaPrivilege.",
                ERROR_PRIVILEGE_NOT_HELD => "Privilege yang diperlukan tidak dimiliki (SeAssignPrimaryTokenPrivilege atau SeIncreaseQuotaPrivilege).",
                ERROR_FILE_NOT_FOUND => "Agent executable tidak ditemukan: " + _serviceOptions.AgentExePath,
                ERROR_PATH_NOT_FOUND => "Path tidak ditemukan: " + _serviceOptions.AgentExePath + " atau working directory",
                _ => "CreateProcessAsUser gagal dengan Win32 Error: " + err
            };

            _logger.LogError("CreateProcessAsUser gagal: {ErrorMsg} (Error: {Error})", errorMsg, err);
            throw new InvalidOperationException(errorMsg);
        }

        if (processInfo.hThread != nint.Zero)
            CloseHandle(processInfo.hThread);

        return processInfo;
    }

    private string ResolvePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;
        if (Path.IsPathRooted(path))
            return path;
        if (path.Length >= 2 && path[1] == ':' && char.IsLetter(path[0]))
            return path;
        if (path.Trim() == ".")
            return AppContext.BaseDirectory;
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, path));
    }
}