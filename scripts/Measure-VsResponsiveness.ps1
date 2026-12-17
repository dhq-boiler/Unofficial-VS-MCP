#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$StatePath,
    [ValidateSet('Idle','Help','BuildIdle','BuildHelp')][string]$Scenario = 'Help',
    [ValidateRange(1,500)][int]$Count = 100,
    [string]$OutputDirectory = $env:TEMP
)
$ErrorActionPreference = 'Stop'
$state = Get-Content -LiteralPath $StatePath -Raw | ConvertFrom-Json
$sample = (Resolve-Path "$PSScriptRoot/../samples/DebugWatchdog/DebugWatchdog.sln").Path
$vs = Get-Process -Id $state.ProcessId
$portFile = "$env:LOCALAPPDATA\VsMcp\server.$($vs.Id).port"
function Get-SampleEndpoint {
    $server = Get-Content -LiteralPath $portFile -Raw | ConvertFrom-Json
    if ($state.DesktopName -cnotmatch '^VsMcp-[0-9a-f]{32}$' -or
        $vs.HasExited -or $vs.ProcessName -ne 'devenv' -or
        $vs.StartTime.ToFileTimeUtc() -ne [long]$state.CreationFileTime -or
        $state.SolutionPath -ne $sample -or $server.sln -ne $sample) {
        throw 'Expected the isolated DebugWatchdog sample instance.'
    }
    "http://localhost:$([int]$server.port)/mcp"
}
$uri = Get-SampleEndpoint
if (!('VsMcp.WindowTiming' -as [type])) {
Add-Type @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace VsMcp {
    public sealed class WindowTiming {
        [DllImport("user32.dll", CharSet=CharSet.Unicode)]
        static extern IntPtr OpenDesktop(string name, int flags, bool inherit, int access);
        [DllImport("user32.dll")] static extern bool SetThreadDesktop(IntPtr desktop);
        [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
        [DllImport("user32.dll", SetLastError=true)]
        static extern IntPtr SendMessageTimeout(IntPtr hwnd, int msg, IntPtr w, IntPtr l, int flags, int timeout, out IntPtr result);
        [DllImport("kernel32.dll")] static extern IntPtr OpenThread(int access, bool inherit, uint tid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll")] static extern bool GetThreadTimes(IntPtr thread, out long start, out long end, out long kernel, out long user);
        public sealed class Sample {
            public string Kind;
            public double StartMs, DurationMs, CpuMs;
            public int Error;
        }
        static long Cpu(IntPtr thread) {
            long a,b,k,u;
            return GetThreadTimes(thread,out a,out b,out k,out u) ? k+u : -1;
        }
        public readonly List<Sample> Window = new List<Sample>();
        public readonly List<Sample> Heartbeat = new List<Sample>();
        public readonly DateTimeOffset Origin = DateTimeOffset.UtcNow;
        readonly Stopwatch clock = Stopwatch.StartNew();
        public double Now { get { return clock.Elapsed.TotalMilliseconds; } }
        volatile bool stop;
        Thread probe, heartbeat;
        IntPtr desktop;
        public string Failure;
        public void Start(string name, int pid) {
            desktop = OpenDesktop(name,0,false,129);
            if (desktop == IntPtr.Zero) throw new InvalidOperationException("Cannot open desktop.");
            probe = new Thread(() => {
                try {
                    if (!SetThreadDesktop(desktop)) throw new InvalidOperationException("Cannot attach probe thread.");
                    using (var vs = Process.GetProcessById(pid)) {
                        var hwnd = vs.MainWindowHandle;
                        int owner;
                        var tid = GetWindowThreadProcessId(hwnd, out owner);
                        if (tid == 0 || owner != pid) throw new InvalidOperationException("VS window unavailable.");
                        var thread = OpenThread(0x0800,false,tid);
                        try {
                            while (!stop && GetWindowThreadProcessId(hwnd,out owner)==tid && owner==pid) {
                                var cpu = Cpu(thread);
                                var t = Now;
                                IntPtr result;
                                var ok = SendMessageTimeout(hwnd,0,IntPtr.Zero,IntPtr.Zero,35,500,out result);
                                int err = ok == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
                                var end = Now;
                                var after = Cpu(thread);
                                Window.Add(new Sample { Kind="WM_NULL", StartMs=t, DurationMs=end-t,
                                    CpuMs=cpu<0 || after<0 ? -1 : (after-cpu)/10000.0, Error=ok==IntPtr.Zero && err==0 ? -1 : err });
                                Thread.Sleep(16);
                            }
                        } finally { if(thread!=IntPtr.Zero) CloseHandle(thread); }
                    }
                } catch(Exception ex) { Failure=ex.Message; }
            });
            // A stopped measurement process can inflate both HTTP and window latency.
            heartbeat = new Thread(() => {
                while (!stop) {
                    var t=Now;
                    Thread.Sleep(16);
                    Heartbeat.Add(new Sample { Kind="Sleep16", StartMs=t, DurationMs=Now-t });
                }
            });
            probe.IsBackground=heartbeat.IsBackground=true;
            probe.Start();
            heartbeat.Start();
        }
        public void Stop() {
            stop=true;
            probe.Join();
            heartbeat.Join();
            CloseDesktop(desktop);
        }
    }
}
'@
}
$meter = [VsMcp.WindowTiming]::new()
$requests = [Collections.Generic.List[object]]::new()
function Invoke-SampleRequest([string]$Name, [hashtable]$Parameters=@{}) {
    if ($Name -ne 'get_help' -and (Get-SampleEndpoint) -ne $uri) { throw 'Endpoint changed.' }
    $start = $meter.Now
    $body = @{jsonrpc='2.0';id=1;method='tools/call';params=@{name=$Name;arguments=$Parameters}} | ConvertTo-Json -Depth 8 -Compress
    $rpc = Invoke-RestMethod $uri -Method Post -ContentType application/json -Body $body -TimeoutSec 65
    $failed = $null -ne $rpc.PSObject.Properties['error'] -or
        ($null -ne $rpc.result.PSObject.Properties['isError'] -and $rpc.result.isError)
    $elapsed = $meter.Now - $start
    $requests.Add([pscustomobject]@{Kind=$Name;StartMs=$start;DurationMs=$elapsed;CpuMs=$null;Error=[int]$failed})
    if ($failed) { throw "Request failed: $Name" }
    if ($Name -like 'build_*' -and !($rpc.result.content[0].text | ConvertFrom-Json).success) { throw "Build failed: $Name" }
}
$path = Join-Path $OutputDirectory ("vs-ui-{0}-{1}-{2}.csv" -f $vs.Id,$Scenario,(Get-Date -Format 'HHmmssfff'))
$begin = $finish = [double]::PositiveInfinity
$meter.Start($state.DesktopName,$vs.Id)
try {
    if ($Scenario -like 'Build*') {
        Invoke-SampleRequest build_solution
        Invoke-SampleRequest build_project @{name='DebugWatchdog';platform='Any CPU'}
        Invoke-SampleRequest file_read @{path=(Join-Path (Split-Path $sample) 'MainWindow.xaml.cs');startLine=2;endLine=4}
    }
    if ($Scenario -like '*Help') { 1..5 | ForEach-Object { Invoke-SampleRequest get_help } }
    $begin = $meter.Now
    for ($i=0; $i -lt $Count; $i++) {
        if ($Scenario -like '*Help') { Invoke-SampleRequest get_help }
        Start-Sleep -Milliseconds 35
    }
    $finish = $meter.Now
} finally {
    $meter.Stop()
    $rows = @($meter.Window) + @($meter.Heartbeat) + @($requests)
    $rows | Sort-Object StartMs | Select-Object @{n='Utc';e={$meter.Origin.AddMilliseconds($_.StartMs).ToString('o')}},
        Kind,StartMs,DurationMs,CpuMs,Error,@{n='Measured';e={$_.StartMs -ge $begin -and $_.StartMs -lt $finish}} |
        Export-Csv -LiteralPath $path
}
if ($meter.Failure) { throw $meter.Failure }
$window = @($meter.Window | Where-Object { $_.StartMs -ge $begin -and $_.StartMs -lt $finish } | Sort-Object DurationMs)
if (!$window.Count) { throw 'No window samples.' }
[pscustomobject]@{
    Scenario=$Scenario;File=$path;Samples=$window.Count;Errors=@($window | Where-Object Error).Count
    P95=$window[[Math]::Floor(0.95*$window.Count)].DurationMs;Max=$window[-1].DurationMs
    MaxIncludingSetup=($meter.Window|Measure-Object DurationMs -Maximum).Maximum
    MaxSleep=($meter.Heartbeat|Measure-Object DurationMs -Maximum).Maximum
}
