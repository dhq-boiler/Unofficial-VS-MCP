#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $StatePath,

    [ValidateRange(1, 300)]
    [int] $TimeoutSeconds = 15
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'This script requires Windows.' }
$state = Get-Content -LiteralPath $StatePath -Raw | ConvertFrom-Json -AsHashtable
$devenv = 'C:\Program Files\Microsoft Visual Studio\18\Community\Common7\IDE\devenv.exe'
$processId = 0
$creationTime = 0L
if ($state -isnot [System.Collections.IDictionary] -or $state.Version -ne 1 -or
    $state.DesktopName -isnot [string] -or $state.DesktopName -cnotmatch '\AVsMcp-[0-9a-f]{32}\z' -or
    $state.ExecutablePath -ne $devenv -or
    -not [int]::TryParse($state.ProcessId, [ref] $processId) -or $processId -le 0 -or
    -not [long]::TryParse($state.CreationFileTime, [ref] $creationTime) -or $creationTime -le 0) {
    throw "Invalid isolated VS state: $StatePath"
}
$sessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId
if ($state.SessionId -ne $sessionId) { throw 'Run this script in the Windows session that started isolated VS.' }

if (-not ('VsMcp.IsolatedVsCloser' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace VsMcp
{
    public static class IsolatedVsCloser
    {
        private delegate bool EnumDesktopWindowCallback(IntPtr window, IntPtr parameter);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenDesktop(string name, uint flags, bool inherit, uint access);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseDesktop(IntPtr desktop);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetThreadDesktop(IntPtr desktop);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EnumDesktopWindows(IntPtr desktop, EnumDesktopWindowCallback callback, IntPtr parameter);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr window, uint command);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowLong(IntPtr window, int index);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr window);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        private static uint GetMainWindowThread(IntPtr window, int expectedProcessId)
        {
            const uint GetOwner = 4;
            const int Style = -16, ExtendedStyle = -20;
            const int MainFrameControls = 0x000B0000, ToolWindow = 0x00000080;
            uint thread = GetWindowThreadProcessId(window, out int processId);
            if (thread == 0 || processId != expectedProcessId || !IsWindowVisible(window) ||
                GetWindow(window, GetOwner) != IntPtr.Zero || GetWindowTextLength(window) == 0 ||
                (GetWindowLong(window, Style) & MainFrameControls) != MainFrameControls ||
                (GetWindowLong(window, ExtendedStyle) & ToolWindow) != 0)
                return 0;

            return thread;
        }

        public static void RequestClose(string desktopName, int processId)
        {
            const uint DesktopReadObjects = 0x0001, DesktopWriteObjects = 0x0080;
            IntPtr desktop = OpenDesktop(desktopName, 0, false, DesktopReadObjects | DesktopWriteObjects);
            if (desktop == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenDesktop failed.");

            try
            {
                ExceptionDispatchInfo failure = null;
                // SetThreadDesktop can fail on the caller's thread if its host already owns windows.
                var worker = new Thread(() =>
                {
                    try
                    {
                        if (!SetThreadDesktop(desktop))
                            throw new Win32Exception(Marshal.GetLastWin32Error(), "SetThreadDesktop failed.");

                        CloseMainWindow(desktop, desktopName, processId);
                    }
                    catch (Exception error)
                    {
                        failure = ExceptionDispatchInfo.Capture(error);
                    }
                });
                worker.Start();
                worker.Join();
                failure?.Throw();
            }
            finally
            {
                CloseDesktop(desktop);
            }
        }

        private static void CloseMainWindow(IntPtr desktop, string desktopName, int processId)
        {
            const uint WmClose = 0x0010;
            var candidates = new List<(IntPtr Window, uint Thread)>();
            if (!EnumDesktopWindows(desktop, (window, parameter) =>
            {
                uint thread = GetMainWindowThread(window, processId);
                if (thread != 0) candidates.Add((window, thread));
                return true;
            }, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "EnumDesktopWindows failed.");

            if (candidates.Count != 1)
                throw new InvalidOperationException($"Expected one VS main window on {desktopName}; found {candidates.Count}.");

            var candidate = candidates[0];
            if (GetMainWindowThread(candidate.Window, processId) != candidate.Thread || !IsWindowEnabled(candidate.Window))
                throw new InvalidOperationException("The VS main window changed or is blocked by a dialog.");

            if (!PostMessage(candidate.Window, WmClose, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Posting WM_CLOSE failed.");
        }
    }
}
'@
}

$process = Get-Process -Id $processId -ErrorAction SilentlyContinue
if ($null -eq $process) { return "Visual Studio has already exited (PID $processId)." }
try {
    # Retain a handle across enumeration and posting so the process ID cannot be reused.
    $null = $process.SafeHandle
    if ($process.SessionId -ne $sessionId -or $process.StartTime.ToFileTimeUtc() -ne $creationTime -or
        $process.Path -ne $devenv) {
        throw "PID $processId does not match the Visual Studio process recorded in $StatePath."
    }

    if ($process.HasExited) { return "Visual Studio has already exited (PID $processId)." }
    [VsMcp.IsolatedVsCloser]::RequestClose($state.DesktopName, $processId)
    if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
        throw "Sent WM_CLOSE to PID $processId, but Visual Studio is still running after $TimeoutSeconds seconds. State file: $StatePath"
    }
    "Visual Studio exited (PID $processId)."
}
finally {
    $process.Dispose()
}
