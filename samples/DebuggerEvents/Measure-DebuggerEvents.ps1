#Requires -Version 7.0
<#
.SYNOPSIS
Compares three debugger workflows against an already-open DebuggerEvents solution.
.EXAMPLE
./Measure-DebuggerEvents.ps1 -VsPid 12345
.DESCRIPTION
Open the sample in Debug configuration with the debug tools enabled and a single
enabled breakpoint at Program.cs:23. Use the default exception settings.
Each row covers debug_start through the final diagnostic response, including
polling delays. Preflight checks and debug_stop are outside the measurement.
ResponseBytes counts only the UTF-8 HTTP response bodies, including the JSON-RPC envelopes.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateRange(1, [int]::MaxValue)]
    [int]$VsPid,

    [string]$SolutionPath = (Join-Path $PSScriptRoot 'DebuggerEvents.sln')
)

$ErrorActionPreference = 'Stop'
$solution = (Resolve-Path -LiteralPath $SolutionPath).ProviderPath
if ([IO.Path]::GetFileName($solution) -ne 'DebuggerEvents.sln') {
    throw "Expected DebuggerEvents.sln, got '$solution'."
}
$program = Join-Path (Split-Path -Parent $solution) 'Program.cs'
$portFile = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) "VsMcp/server.$VsPid.port"
if ((Get-Process -Id $VsPid).ProcessName -ne 'devenv') {
    throw "PID $VsPid is not a Visual Studio process."
}
$server = Get-Content -LiteralPath $portFile -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable
if (!$server.sln -or [IO.Path]::GetFullPath($server.sln) -ne $solution) {
    throw "'$portFile' reports '$($server.sln)'. Expected '$solution'."
}
if (($server.port -isnot [long] -and $server.port -isnot [int]) -or $server.port -lt 1 -or $server.port -gt 65535) {
    throw "Invalid port in '$portFile'."
}
$uri = "http://localhost:$($server.port)/mcp"
$script:requestId = 0
$script:measurement = $null

function Invoke-DebugTool([string]$Name, [hashtable]$Arguments = @{}, [switch]$AsJson) {
    $id = ++$script:requestId
    $json = @{
        jsonrpc = '2.0'
        id = $id
        method = 'tools/call'
        params = @{ name = $Name; arguments = $Arguments }
    } | ConvertTo-Json -Compress -Depth 8
    $body = [Net.Http.StringContent]::new($json, [Text.Encoding]::UTF8, 'application/json')
    try {
        $response = $client.PostAsync($uri, $body).GetAwaiter().GetResult()
        try {
            $null = $response.EnsureSuccessStatusCode()
            $bytes = $response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
        } finally {
            $response.Dispose()
        }
    } finally {
        $body.Dispose()
    }

    if ($null -ne $script:measurement) {
        $script:measurement.Calls++
        $script:measurement.ResponseBytes += $bytes.Length
    }
    $rpc = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json -AsHashtable
    if ($rpc['error']) { throw "${Name}: $($rpc.error.message)" }
    $content = @($rpc.result.content)[0]
    if ($rpc.result['isError']) { throw "${Name}: $($content.text)" }
    if ($rpc.id -ne $id -or $content.type -ne 'text') { throw "Invalid response to $Name." }
    if ($AsJson) { return ($content.text | ConvertFrom-Json -AsHashtable) }
    return $content.text
}

function Wait-ForBreak {
    $wait = [Diagnostics.Stopwatch]::StartNew()
    do {
        $mode = (Invoke-DebugTool debug_get_mode -AsJson).mode
        if ($mode -eq 'Break') { return }
        Start-Sleep -Milliseconds 100
    } while ($wait.Elapsed.TotalSeconds -lt 30)
    throw "Timed out waiting for Break (last mode: $mode)."
}

function Wait-ForDebugEvent([string]$Kind, [hashtable]$Arguments) {
    $Arguments.events = @($Kind)
    $event = Invoke-DebugTool debug_wait_for_event $Arguments -AsJson
    if ($event.timedOut -or $event.event -ne $Kind -or $event['unavailable']) {
        throw "Expected debugger event '$Kind': $($event | ConvertTo-Json -Compress)"
    }
    return $event
}

function Measure-Trial([int]$Round, [int]$Position, [string]$Workflow) {
    if ((Invoke-DebugTool debug_get_mode -AsJson).mode -ne 'Design') {
        throw 'Visual Studio must be in Design mode before each trial.'
    }
    $metrics = @{ Calls = 0; ResponseBytes = 0L }
    $script:measurement = $metrics
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    $failure = $null
    $logReads = 0
    try {
        $null = Invoke-DebugTool debug_start
        if ($Workflow -eq 'Polling') {
            Wait-ForBreak
            $locals = (Invoke-DebugTool debug_get_locals -AsJson).locals
            $null = Invoke-DebugTool debug_continue
            Wait-ForBreak
            $outerType = (Invoke-DebugTool debug_evaluate @{ expression = '$exception' } -AsJson).type
            $innerType = (Invoke-DebugTool debug_evaluate @{ expression = '$exception.InnerException' } -AsJson).type
            $frames = (Invoke-DebugTool debug_get_callstack -AsJson).frames
        } else {
            $locals = (Wait-ForDebugEvent breakpoint @{ includeLocals = $true }).locals
            $null = Invoke-DebugTool debug_continue
            $options = @{}
            if ($Workflow -eq 'EventSearch') {
                $options = @{ debugOutputPattern = 'ORD-1002'; contextLines = 1; includeSource = $false; includeLocals = $false }
            }
            $snapshot = (Wait-ForDebugEvent exception $options).snapshot
            $outerType = $snapshot.exception.type
            $innerType = $snapshot.exception.inner.type
            $frames = $snapshot.callstack
            if ($Workflow -eq 'EventSearch') {
                $log = $snapshot.debugOutput
                $expected = '(?m)^\s*数量エラー ORD-1002 数量=three\r?$'
                # VS may publish the exception stop before flushing the Debug pane.
                while ($log -cnotmatch $expected -and $logReads -lt 3) {
                    Start-Sleep -Milliseconds 150
                    $log = (Invoke-DebugTool output_read @{ pane = 'Debug'; pattern = 'ORD-1002'; contextLines = 1 } -AsJson).content
                    $logReads++
                }
                if ($log -cnotmatch $expected) {
                    throw 'Filtered Debug output is missing the ORD-1002 quantity error line.'
                }
            }
        }
        $elapsed.Stop()

        $order = $locals | Where-Object name -CEQ 'orderNumber'
        $quantity = $locals | Where-Object name -CEQ 'quantityText'
        if (([string]$order.value).Trim('"') -cne 'ORD-1002' -or ([string]$quantity.value).Trim('"') -cne 'three') {
            throw 'Expected locals orderNumber = ORD-1002 and quantityText = three.'
        }
        if ($outerType -cnotmatch '^(System\.)?InvalidOperationException$' -or
            $innerType -cnotmatch '^(?:(?:System\.)?Exception \{(?:System\.)?FormatException\}|(?:System\.)?FormatException)$') {
            throw "Unexpected exception types '$outerType' and '$innerType'."
        }
        if (!($frames | Where-Object { $_.line -eq 24 -and $_.fileName -and [IO.Path]::GetFullPath($_.fileName) -eq $program })) {
            throw "No call stack frame at ${program}:24."
        }
    } catch {
        $failure = $_
        throw "Round $Round, ${Workflow}: $($_.Exception.Message)"
    } finally {
        $script:measurement = $null
        try {
            $null = Invoke-DebugTool debug_stop
        } catch {
            if (!$failure) { throw }
            Write-Warning "debug_stop after failed trial: $($_.Exception.Message)"
        }
    }

    [pscustomobject]@{
        Round = $Round
        Position = $Position
        Workflow = $Workflow
        ElapsedMs = [Math]::Round($elapsed.Elapsed.TotalMilliseconds, 2)
        Calls = $metrics.Calls
        ExtraLogReads = $logReads
        ResponseBytes = $metrics.ResponseBytes
    }
}

$handler = [Net.Http.HttpClientHandler]::new()
$handler.UseProxy = $false
$handler.AllowAutoRedirect = $false
$client = [Net.Http.HttpClient]::new($handler)
$client.Timeout = [TimeSpan]::FromSeconds(80)
try {
    $current = Invoke-DebugTool solution_info -AsJson
    if (!$current.fullName -or [IO.Path]::GetFullPath($current.fullName) -ne $solution) {
        throw "Visual Studio has '$($current.fullName)' open. Expected '$solution'."
    }
    if ((Invoke-DebugTool debug_get_mode -AsJson).mode -ne 'Design') {
        throw 'Visual Studio must be in Design mode before measurement.'
    }
    $breakpoints = @((Invoke-DebugTool breakpoint_list -AsJson).breakpoints)
    if ($breakpoints.Count -ne 1 -or !$breakpoints[0].enabled -or $breakpoints[0].line -ne 23 -or
        !$breakpoints[0].file -or [IO.Path]::GetFullPath($breakpoints[0].file) -ne $program) {
        throw "Set exactly one enabled breakpoint at ${program}:23 before measurement."
    }

    $workflows = 'Polling', 'EventDefault', 'EventSearch'
    for ($round = 0; $round -lt $workflows.Count; $round++) {
        for ($position = 0; $position -lt $workflows.Count; $position++) {
            Measure-Trial ($round + 1) ($position + 1) $workflows[($round + $position) % $workflows.Count]
        }
    }
} finally {
    $client.Dispose()
}
