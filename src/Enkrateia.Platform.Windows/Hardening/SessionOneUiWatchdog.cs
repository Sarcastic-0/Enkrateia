using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace Enkrateia.Platform.Windows.Hardening;

/// <summary>
/// 24/7 Session-1 UI Watchdog hosted inside Enkrateia.Service (LocalSystem Session 0).
/// Every 5 seconds, verifies Enkrateia.UI.exe is running in the active interactive user desktop session.
/// If killed in Task Manager or exited, relaunches "Enkrateia.UI.exe --minimized" cleanly into winsta0\default
/// via WTSQueryUserToken + DuplicateTokenEx + CreateProcessAsUserW so BrowserUrlGuard and the 5-minute HUD stay active 24/7.
/// </summary>
public sealed class SessionOneUiWatchdog : IAsyncDisposable
{
    private const uint InvalidSessionId = 0xFFFFFFFF;
    private const uint MaximumAllowed = 0x02000000;
    private const int SecurityIdentification = 2;
    private const int TokenPrimary = 1;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint NormalPriorityClass = 0x00000020;

    private readonly string _uiExecutablePath;
    private readonly ILogger? _logger;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public SessionOneUiWatchdog(string uiExecutablePath, ILogger? logger = null)
    {
        _uiExecutablePath = Path.GetFullPath(uiExecutablePath);
        _logger = logger;
    }

    public void Start(CancellationToken externalToken = default)
    {
        if (_cts is not null) return;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        CancellationToken token = _cts.Token;
        _loopTask = Task.Run(() => RunWatchdogLoopAsync(token), CancellationToken.None);
    }

    private async Task RunWatchdogLoopAsync(CancellationToken token)
    {
        // Initial 5s grace on service startup so normal logon auto-start can launch first
        try { await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                try
                {
                    EnsureUiRunningInActiveConsoleSession();
                }
                catch (Exception ex)
                {
                    _logger?.LogDebug(ex, "SessionOneUiWatchdog tick deferred.");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public bool EnsureUiRunningInActiveConsoleSession()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(_uiExecutablePath))
        {
            return false;
        }

        uint activeSessionId = WTSGetActiveConsoleSessionId();
        if (activeSessionId == InvalidSessionId || activeSessionId == 0)
        {
            // No interactive desktop session logged in yet
            return false;
        }

        string stem = Path.GetFileNameWithoutExtension(_uiExecutablePath);
        Process[] existing = Process.GetProcessesByName(stem);
        bool alreadyRunningInSession = false;
        foreach (Process p in existing)
        {
            using (p)
            {
                try
                {
                    if ((uint)p.SessionId == activeSessionId && !p.HasExited)
                    {
                        alreadyRunningInSession = true;
                    }
                }
                catch
                {
                }
            }
        }

        if (alreadyRunningInSession)
        {
            return true;
        }

        return TryLaunchUiInUserSession(activeSessionId);
    }

    private bool TryLaunchUiInUserSession(uint sessionId)
    {
        IntPtr userToken = IntPtr.Zero;
        IntPtr primaryToken = IntPtr.Zero;
        IntPtr envBlock = IntPtr.Zero;

        try
        {
            if (!WTSQueryUserToken(sessionId, out userToken))
            {
                return false;
            }

            var sa = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>() };
            if (!DuplicateTokenEx(
                    userToken,
                    MaximumAllowed,
                    ref sa,
                    SecurityIdentification,
                    TokenPrimary,
                    out primaryToken))
            {
                return false;
            }

            CreateEnvironmentBlock(out envBlock, primaryToken, inherit: false);

            var startupInfo = new StartupInfo
            {
                Cb = Marshal.SizeOf<StartupInfo>(),
                Desktop = @"winsta0\default"
            };

            string commandLine = $"\"{_uiExecutablePath}\" --minimized";
            string? workingDir = Path.GetDirectoryName(_uiExecutablePath);
            uint flags = NormalPriorityClass | (envBlock != IntPtr.Zero ? CreateUnicodeEnvironment : 0u);

            bool launched = CreateProcessAsUserW(
                primaryToken,
                _uiExecutablePath,
                commandLine,
                ref sa,
                ref sa,
                inheritHandles: false,
                flags,
                envBlock,
                workingDir,
                ref startupInfo,
                out ProcessInformation procInfo);

            if (launched)
            {
                if (procInfo.ProcessHandle != IntPtr.Zero) CloseHandle(procInfo.ProcessHandle);
                if (procInfo.ThreadHandle != IntPtr.Zero) CloseHandle(procInfo.ThreadHandle);
                _logger?.LogInformation("SessionOneUiWatchdog relaunched Enkrateia.UI.exe --minimized in Session {SessionId}.", sessionId);
                return true;
            }

            return false;
        }
        finally
        {
            if (envBlock != IntPtr.Zero) DestroyEnvironmentBlock(envBlock);
            if (primaryToken != IntPtr.Zero) CloseHandle(primaryToken);
            if (userToken != IntPtr.Zero) CloseHandle(userToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            if (_loopTask is not null)
            {
                try { await _loopTask.ConfigureAwait(false); } catch { }
            }
            _cts.Dispose();
            _cts = null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Cb;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, CbReserved2;
        public IntPtr LpReserved2, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr ProcessHandle;
        public IntPtr ThreadHandle;
        public int ProcessId;
        public int ThreadId;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr phToken);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(
        IntPtr hExistingToken,
        uint dwDesiredAccess,
        ref SecurityAttributes lpTokenAttributes,
        int impersonationLevel,
        int tokenType,
        out IntPtr phNewToken);

    [DllImport("userenv.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, [MarshalAs(UnmanagedType.Bool)] bool inherit);

    [DllImport("userenv.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUserW(
        IntPtr hToken,
        string? lpApplicationName,
        string? lpCommandLine,
        ref SecurityAttributes lpProcessAttributes,
        ref SecurityAttributes lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref StartupInfo lpStartupInfo,
        out ProcessInformation lpProcessInformation);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
