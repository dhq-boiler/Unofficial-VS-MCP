#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $SolutionPath,

    [ValidateRange(1, 3600)]
    [int] $TimeoutSeconds = 120
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'This script requires Windows.' }
if (-not [IO.Path]::IsPathFullyQualified($SolutionPath)) {
    throw '-SolutionPath must be an absolute Windows path.'
}
$solution = Get-Item -LiteralPath $SolutionPath
if ($solution -isnot [IO.FileInfo] -or $solution.Extension -notin '.sln', '.slnx') {
    throw '-SolutionPath must identify an existing .sln or .slnx file.'
}
$devenv = 'C:\Program Files\Microsoft Visual Studio\18\Community\Common7\IDE\devenv.exe'
if (-not [IO.File]::Exists($devenv)) { throw "Visual Studio executable not found: $devenv" }

if (-not ('VsMcp.IsolatedVsLauncher' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace VsMcp
{
    public static class IsolatedVsLauncher
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public int Size;
            public string Reserved, Desktop, Title;
            public int X, Y, Width, Height, XChars, YChars, FillAttribute, Flags;
            public short ShowWindow, ReservedSize;
            public IntPtr ReservedBytes, StandardInput, StandardOutput, StandardError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInfo
        {
            public IntPtr Process, Thread;
            public int ProcessId, ThreadId;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr devMode,
            uint flags, uint access, IntPtr securityAttributes);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseDesktop(IntPtr desktop);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcess(string application, StringBuilder commandLine,
            IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint flags,
            IntPtr environment, string currentDirectory, ref StartupInfo startup, out ProcessInfo process);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(IntPtr process, out long creationTime,
            out long exitTime, out long kernelTime, out long userTime);

        public sealed class Launch : IDisposable
        {
            private readonly IntPtr desktop, process;
            public int ProcessId { get; }
            public long CreationTime { get; }

            internal Launch(IntPtr desktop, IntPtr process, int processId, long creationTime)
            {
                this.desktop = desktop;
                this.process = process;
                ProcessId = processId;
                CreationTime = creationTime;
            }

            public void Dispose()
            {
                CloseHandle(process);
                CloseDesktop(desktop);
            }
        }

        public static Launch Start(string desktopName, string executable, string solution, string workingDirectory)
        {
            const uint DesktopCreateWindow = 0x0002;
            IntPtr desktop = CreateDesktop(desktopName, IntPtr.Zero, IntPtr.Zero, 0, DesktopCreateWindow, IntPtr.Zero);
            if (desktop == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateDesktop failed.");

            ProcessInfo process = default;
            try
            {
                var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = desktopName };
                var commandLine = new StringBuilder($"\"{executable}\" /RootSuffix Exp /NoSplash \"{solution}\"");
                if (!CreateProcess(executable, commandLine, IntPtr.Zero, IntPtr.Zero, false, 0,
                    IntPtr.Zero, workingDirectory, ref startup, out process))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcess failed.");

                if (!GetProcessTimes(process.Process, out long creationTime, out _, out _, out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "GetProcessTimes failed.");

                return new Launch(desktop, process.Process, process.ProcessId, creationTime);
            }
            catch
            {
                if (process.Process != IntPtr.Zero) CloseHandle(process.Process);
                CloseDesktop(desktop);
                throw;
            }
            finally
            {
                if (process.Thread != IntPtr.Zero) CloseHandle(process.Thread);
            }
        }
    }
}
'@
}

$sessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId
$mutex = [Threading.Mutex]::new($false, 'Local\VsMcp.IsolatedVs.Exp')
$ownsMutex = $false
$launch = $null
$process = $null
$stateStream = $null
try {
    try { $ownsMutex = $mutex.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $ownsMutex = $true }
    if (-not $ownsMutex) { throw 'Another isolated VS launch is in progress in this session.' }

    foreach ($instance in Get-CimInstance -ClassName Win32_Process -Filter "Name = 'devenv.exe'") {
        $commandLine = $instance.CommandLine
        if ($commandLine -match '(?i)(?:^|\s)"?[-/]rootsuffix(?:"?\s+"?|[:=]"?)Exp"?(?=\s|$)') {
            throw "The Exp profile is already in use by devenv.exe (PID $($instance.ProcessId))."
        }
        if (-not $commandLine -and $instance.SessionId -eq $sessionId) {
            throw "Cannot check the profile of devenv.exe (PID $($instance.ProcessId))."
        }
    }

    $desktopName = "VsMcp-$([Guid]::NewGuid().ToString('N'))"
    $portFolder = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'VsMcp'
    $stateFolder = Join-Path $portFolder 'isolated-vs'
    [IO.Directory]::CreateDirectory($stateFolder) | Out-Null
    $statePath = Join-Path $stateFolder "$desktopName.json"
    $stateStream = [IO.File]::Open($statePath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)

    $launch = [VsMcp.IsolatedVsLauncher]::Start($desktopName, $devenv, $solution.FullName, $solution.DirectoryName)
    $startTimeUtc = [DateTime]::FromFileTimeUtc($launch.CreationTime)
    $state = [ordered]@{
        Version = 1
        ProcessId = $launch.ProcessId
        CreationFileTime = $launch.CreationTime.ToString([Globalization.CultureInfo]::InvariantCulture)
        SessionId = $sessionId
        DesktopName = $desktopName
        ExecutablePath = $devenv
        SolutionPath = $solution.FullName
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($state | ConvertTo-Json))
    $stateStream.Write($bytes, 0, $bytes.Length)
    $stateStream.Dispose()
    $stateStream = $null

    Write-Verbose "Recovery state file: $statePath"
    $process = [Diagnostics.Process]::GetProcessById($launch.ProcessId)
    $portPath = Join-Path $portFolder "server.$($launch.ProcessId).port"
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($process.HasExited) { throw "Visual Studio exited before the solution was ready (PID $($launch.ProcessId))." }

        $portData = $null
        try {
            $portFile = Get-Item -LiteralPath $portPath
            if ($portFile.LastWriteTimeUtc -ge $startTimeUtc) {
                $portData = Get-Content -LiteralPath $portPath -Raw | ConvertFrom-Json -AsHashtable
            }
        }
        catch [System.Management.Automation.ItemNotFoundException], [IO.IOException], [System.ArgumentException], [System.InvalidOperationException] {
            # The server rewrites the port file in place, so a read can see an incomplete update.
        }

        if ($portData -is [System.Collections.IDictionary] -and
            $portData.sln -is [string] -and
            [string]::Equals($portData.sln, $solution.FullName, [StringComparison]::OrdinalIgnoreCase) -and
            ($portData.port -is [long] -or $portData.port -is [int]) -and
            $portData.port -ge 1 -and $portData.port -le 65535 -and
            -not $process.HasExited) {
            return [pscustomobject]@{
                ProcessId = $launch.ProcessId
                StartTimeUtc = $startTimeUtc
                DesktopName = $desktopName
                McpUrl = "http://localhost:$($portData.port)/mcp"
                StatePath = $statePath
            }
        }

        Start-Sleep -Milliseconds 200
    } while ($timer.Elapsed.TotalSeconds -lt $TimeoutSeconds)
    throw "Timed out after $TimeoutSeconds seconds waiting for $portPath to report '$($solution.FullName)'."
}
catch {
    if ($null -ne $launch) {
        throw "$_`nPID: $($launch.ProcessId). Recovery state file: $statePath"
    }
    throw
}
finally {
    if ($null -ne $stateStream) {
        $stateStream.Dispose()
        if ($null -eq $launch) { Remove-Item -LiteralPath $statePath -ErrorAction SilentlyContinue }
    }
    if ($null -ne $process) { $process.Dispose() }
    if ($null -ne $launch) { $launch.Dispose() }
    if ($ownsMutex) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
