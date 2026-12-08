# Self-test for several windows and chats at once.
# Opens test\multi-chat-test.html in two Edge windows (2 windows x 2 chats) and runs a separate, labelled
# copy of AutoAccept ("AutoAccept (test)") against them. Takes about a minute; both windows close at the end.
#   powershell -ExecutionPolicy Bypass -File test\run-multi-chat-test.ps1
# Expected: both windows report "ok=13 bad=0 of 13".
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'dist\AutoAccept.exe'
$cfg = Join-Path $PSScriptRoot 'test-config.json'
$log = Join-Path $PSScriptRoot 'test-config-history.log'
$page = Join-Path $PSScriptRoot 'multi-chat-test.html'
$profile = Join-Path $env:TEMP 'autoaccept-edge-test-profile'
$edge = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") |
  Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not (Test-Path $exe)) { throw "Build first: $exe not found" }
if (-not $edge) { throw "Microsoft Edge not found" }

function Stop-TestEdge {
  Get-CimInstance Win32_Process -Filter "Name='msedge.exe'" | Where-Object { $_.CommandLine -like '*autoaccept-edge-test-profile*' } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
}

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
function Get-TestTitles {
  # every top-level window (Get-Process only reports one window per process)
  $all = [System.Windows.Automation.AutomationElement]::RootElement.FindAll(
    [System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
  @($all | ForEach-Object { $_.Current.Name } | Where-Object { $_ -like 'AutoAccept Test w*' } | Sort-Object)
}

Stop-TestEdge
Start-Sleep -Milliseconds 800
# .NET instead of Remove-Item: PowerShell 5.1's Remove-Item fails on 8.3 paths such as C:\Users\USERNA~1\...\Temp.
if ([IO.Directory]::Exists($profile)) { try { [IO.Directory]::Delete($profile, $true) } catch { } }

# The test copy: its own name (AUTOACCEPT_INSTANCE), settings (test-config.json) and log, so it runs
# next to your normal AutoAccept without touching it.
$env:AUTOACCEPT_INSTANCE = 'test'
$running = Get-CimInstance Win32_Process -Filter "Name='AutoAccept.exe'" | Where-Object { $_.CommandLine -like '*test-config.json*' }
if (-not $running) { & $exe --config $cfg --startup; Start-Sleep -Seconds 2 }
if (-not (Test-Path $log)) { New-Item -ItemType File $log | Out-Null }
$before = @(Get-Content $log).Count

# Both windows run the same schedule from the same start time.
$t0 = [DateTimeOffset]::UtcNow.AddSeconds(8).ToUnixTimeMilliseconds()
$url = ([Uri]$page).AbsoluteUri
$common = @("--user-data-dir=`"$profile`"", '--no-first-run', '--no-default-browser-check', '--disable-sync',
  '--disable-background-timer-throttling', '--disable-renderer-backgrounding', '--disable-backgrounding-occluded-windows')
Start-Process $edge -ArgumentList ($common + @('--window-size=720,520', '--window-position=60,60', "--app=$url#w1@$t0"))
Start-Sleep -Milliseconds 1500
Start-Process $edge -ArgumentList ($common + @('--window-size=720,520', '--window-position=800,60', "--app=$url#w2@$t0"))

# Part 3 of the test: "the user clicks skip" while chat A's prompt counts down.
$deadline = (Get-Date).AddSeconds(100)
$seen = $before
do {
  Start-Sleep -Milliseconds 120
  $lines = @(Get-Content $log -Encoding UTF8)
  for ($i = $seen; $i -lt $lines.Count; $i++) {
    if ($lines[$i] -match '\sPENDING\s' -and $lines[$i] -like '*npm run lint*') { & $exe --config $cfg --skip }
  }
  $seen = $lines.Count
  $titles = Get-TestTitles
} until ((@($titles | Where-Object { $_ -like '*DONE*' }).Count -ge 2) -or (Get-Date) -gt $deadline)

"---- results ----"
$titles
"---- log ----"
Get-Content $log -Encoding UTF8 | Select-Object -Skip $before | ForEach-Object {
  if ($_ -match '^\S+ (\S+)\s+([A-Z]+)\s+(.*?)(  \| window:\s*(.*))?$') {
    $time = $Matches[1]; $kind = $Matches[2]; $text = $Matches[3]; $wt = "$($Matches[5])"
    $w = if ($wt -match 'Test (w\d)') { $Matches[1] } else { '  ' }
    "{0} {1} {2,-8} {3}" -f $time, $w, $kind, $text.Substring(0, [Math]::Min(140, $text.Length))
  }
}
Stop-TestEdge
& $exe --config $cfg --quit
$failed = @($titles | Where-Object { $_ -notmatch 'ok=13 bad=0' }).Count -gt 0 -or $titles.Count -lt 2
if ($failed) { "FAILED"; exit 1 } else { "PASSED"; exit 0 }
