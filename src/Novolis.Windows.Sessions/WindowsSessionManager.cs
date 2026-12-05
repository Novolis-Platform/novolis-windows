using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Novolis.Windows.Sessions;

/// <summary>Reads the active Windows interactive session without owning a user interface.</summary>
public sealed class WindowsSessionManager
{
    private const uint CurrentServer = 0;
    private const uint InvalidSessionId = 0xFFFFFFFF;

    /// <summary>Gets the active console session id, or <see langword="null"/> when no console exists.</summary>
    public uint? TryGetActiveConsoleSessionId()
    {
        var sessionId = WtsGetActiveConsoleSessionId();
        return sessionId == InvalidSessionId ? null : sessionId;
    }

    /// <summary>Reads the active console session and its user identity.</summary>
    public bool TryGetActiveSession(out WindowsSessionInfo? session)
    {
        session = null;
        var sessionId = TryGetActiveConsoleSessionId();
        if (sessionId is null)
            return false;

        var userName = QueryString(sessionId.Value, WtsInfoClass.UserName);
        if (string.IsNullOrWhiteSpace(userName))
            return false;

        var domainName = QueryString(sessionId.Value, WtsInfoClass.DomainName) ?? string.Empty;
        var state = QueryState(sessionId.Value);
        session = new WindowsSessionInfo(
            sessionId.Value,
            userName,
            domainName,
            state == WtsConnectState.Active);
        return session.IsActive;
    }

    /// <summary>
    /// Determines whether the supplied executable is already running in the
    /// active interactive session.
    /// </summary>
    public bool IsProcessRunningInActiveSession(string executablePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        var sessionId = TryGetActiveConsoleSessionId();
        if (sessionId is null)
            return false;

        var processName = Path.GetFileNameWithoutExtension(executablePath);
        if (string.IsNullOrWhiteSpace(processName))
            return false;

        foreach (var process in Process.GetProcessesByName(processName))
        {
            using (process)
            {
                try
                {
                    if (process.SessionId != sessionId.Value)
                        continue;

                    try
                    {
                        var path = process.MainModule?.FileName;
                        if (string.IsNullOrWhiteSpace(path)
                            || string.Equals(
                                Path.GetFullPath(path),
                                Path.GetFullPath(executablePath),
                                StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                    catch (Win32Exception)
                    {
                        // A matching process name and session is sufficient
                        // when Windows denies access to its module path.
                        return true;
                    }
                }
                catch (InvalidOperationException)
                {
                    // The process exited while it was being inspected.
                }
                catch (Win32Exception)
                {
                    // The process was not inspectable; continue with peers.
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Starts a helper executable inside the active user's interactive session.
    /// The child is created without a visible console window.
    /// </summary>
    public bool TryStartInActiveSession(
        string executablePath,
        string arguments,
        out int errorCode)
    {
        ArgumentNullException.ThrowIfNull(executablePath);
        ArgumentNullException.ThrowIfNull(arguments);
        errorCode = 0;
        if (!File.Exists(executablePath))
        {
            errorCode = unchecked((int)0x80070002);
            return false;
        }

        var sessionId = TryGetActiveConsoleSessionId();
        if (sessionId is null)
        {
            errorCode = unchecked((int)0x80070490);
            return false;
        }

        // The packaged Reach launcher is deliberately per-user. When it is
        // started from the user's startup folder it already runs in the
        // active interactive session, so starting the helper directly avoids
        // requiring WTSQueryUserToken/SeTcbPrivilege.
        if (TryStartInCurrentInteractiveSession(
                executablePath,
                arguments,
                sessionId.Value,
                out var interactiveErrorCode))
        {
            errorCode = 0;
            return true;
        }

        if (!WtsQueryUserToken(sessionId.Value, out var impersonationToken)
            || impersonationToken == IntPtr.Zero)
        {
            errorCode = Marshal.GetLastWin32Error();
            var fallbackErrorCode = interactiveErrorCode;
            if (errorCode == 1314
                && TryStartInCurrentInteractiveSession(
                    executablePath,
                    arguments,
                    sessionId.Value,
                    out fallbackErrorCode))
            {
                errorCode = 0;
                return true;
            }

            if (fallbackErrorCode != 0)
                errorCode = fallbackErrorCode;
            return false;
        }

        try
        {
            return TryCreateProcessAsUser(impersonationToken, executablePath, arguments, out errorCode);
        }
        finally
        {
            CloseHandle(impersonationToken);
        }
    }

    private static bool TryCreateProcessAsUser(
        IntPtr impersonationToken,
        string executablePath,
        string arguments,
        out int errorCode)
    {
        if (!DuplicateTokenEx(
                impersonationToken,
                TokenAllAccess,
                IntPtr.Zero,
                SecurityImpersonation,
                TokenPrimary,
                out var primaryToken)
            || primaryToken == IntPtr.Zero)
        {
            errorCode = Marshal.GetLastWin32Error();
            return false;
        }

        try
        {
            return CreateProcessInSession(primaryToken, executablePath, arguments, out errorCode);
        }
        finally
        {
            CloseHandle(primaryToken);
        }
    }

    private static bool CreateProcessInSession(
        IntPtr primaryToken,
        string executablePath,
        string arguments,
        out int errorCode)
    {
        var environment = IntPtr.Zero;
        try
        {
            CreateEnvironmentBlock(out environment, primaryToken, false);
            var startup = new StartupInfo
            {
                Size = Marshal.SizeOf<StartupInfo>(),
                Desktop = @"winsta0\default",
                ShowWindow = 0,
            };
            var commandLine = new StringBuilder($"\"{executablePath}\" {arguments}".TrimEnd());
            var created = CreateProcessAsUser(
                primaryToken,
                executablePath,
                commandLine,
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                CreateUnicodeEnvironment | CreateNoWindow,
                environment,
                Path.GetDirectoryName(executablePath),
                ref startup,
                out var process);
            if (!created)
            {
                errorCode = Marshal.GetLastWin32Error();
                return false;
            }

            CloseHandle(process.Process);
            CloseHandle(process.Thread);
            errorCode = 0;
            return true;
        }
        finally
        {
            if (environment != IntPtr.Zero)
                DestroyEnvironmentBlock(environment);
        }
    }

    private static bool TryStartInCurrentInteractiveSession(
        string executablePath,
        string arguments,
        uint sessionId,
        out int errorCode)
    {
        errorCode = 0;
        if (!Environment.UserInteractive
            || !ProcessIdToSessionId(GetCurrentProcessId(), out var currentSessionId)
            || currentSessionId != sessionId)
        {
            return false;
        }

        try
        {
            var process = Process.Start(new ProcessStartInfo
            {
                FileName = executablePath,
                Arguments = arguments,
                WorkingDirectory = Path.GetDirectoryName(executablePath),
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            if (process is null)
            {
                errorCode = unchecked((int)0x80004005);
                return false;
            }

            process.Dispose();
            return true;
        }
        catch (Win32Exception exception)
        {
            errorCode = exception.NativeErrorCode;
            return false;
        }
        catch (Exception)
        {
            errorCode = unchecked((int)0x80004005);
            return false;
        }
    }

    private static string? QueryString(uint sessionId, WtsInfoClass infoClass)
    {
        if (!WtsQuerySessionInformation(
                CurrentServer,
                sessionId,
                infoClass,
                out var buffer,
                out var byteCount)
            || buffer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUni(buffer, checked((int)byteCount / 2))?.TrimEnd('\0');
        }
        finally
        {
            WtsFreeMemory(buffer);
        }
    }

    private static WtsConnectState QueryState(uint sessionId)
    {
        if (!WtsQuerySessionInformation(
                CurrentServer,
                sessionId,
                WtsInfoClass.ConnectState,
                out var buffer,
                out _)
            || buffer == IntPtr.Zero)
        {
            return WtsConnectState.Disconnected;
        }

        try
        {
            return (WtsConnectState)Marshal.ReadInt32(buffer);
        }
        finally
        {
            WtsFreeMemory(buffer);
        }
    }

    [DllImport(
        "kernel32.dll",
        EntryPoint = "WTSGetActiveConsoleSessionId")]
    private static extern uint WtsGetActiveConsoleSessionId();

    [DllImport(
        "Wtsapi32.dll",
        EntryPoint = "WTSQuerySessionInformationW",
        CharSet = CharSet.Unicode,
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WtsQuerySessionInformation(
        uint server,
        uint sessionId,
        WtsInfoClass infoClass,
        out IntPtr buffer,
        out uint byteCount);

    [DllImport("Wtsapi32.dll", EntryPoint = "WTSFreeMemory")]
    private static extern void WtsFreeMemory(IntPtr buffer);

    [DllImport(
        "Wtsapi32.dll",
        EntryPoint = "WTSQueryUserToken",
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WtsQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(
        IntPtr existingToken,
        uint desiredAccess,
        IntPtr tokenAttributes,
        int impersonationLevel,
        int tokenType,
        out IntPtr primaryToken);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUser(
        IntPtr token,
        string applicationName,
        StringBuilder commandLine,
        IntPtr processAttributes,
        IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint creationFlags,
        IntPtr environment,
        string? currentDirectory,
        ref StartupInfo startupInfo,
        out ProcessInformation processInformation);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateEnvironmentBlock(
        out IntPtr environment,
        IntPtr token,
        [MarshalAs(UnmanagedType.Bool)] bool inherit);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(
        uint processId,
        out uint sessionId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentProcessId();

    private const uint TokenAllAccess = 0x000F01FF;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNoWindow = 0x08000000;

    private enum WtsInfoClass
    {
        ConnectState = 8,
        UserName = 5,
        DomainName = 7,
    }

    private enum WtsConnectState
    {
        Active = 0,
        Connected = 1,
        ConnectQuery = 2,
        Shadow = 3,
        Disconnected = 4,
        Idle = 5,
        Listen = 6,
        Reset = 7,
        Down = 8,
        Init = 9,
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public int X;
        public int Y;
        public int XSize;
        public int YSize;
        public int XCountChars;
        public int YCountChars;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2;
        public IntPtr Reserved2Pointer;
        public IntPtr StandardInput;
        public IntPtr StandardOutput;
        public IntPtr StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public uint ProcessId;
        public uint ThreadId;
    }
}
