# Self-test for VS Code's tool confirmation card (1.147, Assisted permissions) and the focus guard.
# Opens test\vscode-card-test.html in an Edge window placed outside your screens and runs the labelled test copy
# of AutoAccept ("AutoAccept (test)", test-config.json: only windows titled "AutoAccept Test") against it.
#   powershell -ExecutionPolicy Bypass -File test\run-vscode-card-test.ps1
# Part 1 (cards): 8 cards, expect "ok=8 bad=0". Part 2 (focus): the window is pressed while behind / minimized
# and moved forward right after the click; AutoAccept must put it back. About 1.5 minutes in all.
# Each press briefly takes the focus (that's what the focus guard undoes), so don't run it mid-game.
param(
  [ValidateSet('', 'cards', 'focus')][string]$Only = '',   # run just one part
  [switch]$AcceptOrgRequired                                # cards with acceptOrgRequired on: that card must be pressed
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'dist\AutoAccept.exe'
$cfg = Join-Path $PSScriptRoot 'test-config.json'
$log = Join-Path $PSScriptRoot 'test-config-history.log'
$cardsPlan = 'cards'
if ($AcceptOrgRequired) {
  # a copy of test-config.json with the setting on, in TEMP (its log goes next to it)
  $cfg = Join-Path $env:TEMP 'autoaccept-test-config-org.json'
  $log = Join-Path $env:TEMP 'autoaccept-test-config-org-history.log'
  $json = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'test-config.json')) -replace '\{', "{`n  `"acceptOrgRequired`": true,"
  [IO.File]::WriteAllText($cfg, $json, (New-Object Text.UTF8Encoding($false)))
  $cardsPlan = 'cards-org'
}
$page = Join-Path $PSScriptRoot 'vscode-card-test.html'
$profile = Join-Path $env:TEMP 'autoaccept-edge-test-profile'
$edge = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") |
  Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not (Test-Path $exe)) { throw "Build first: $exe not found" }
if (-not $edge) { throw "Microsoft Edge not found" }

Add-Type -AssemblyName System.Windows.Forms
Add-Type @'
using System; using System.Runtime.InteropServices; using System.Text;
public static class TW {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, IntPtr l);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint f);
  [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint c);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  public static string Title(IntPtr h) { var sb = new StringBuilder(300); GetWindowText(h, sb, 300); return sb.ToString(); }
  public static IntPtr Find(string prefix) {
    IntPtr found = IntPtr.Zero;
    EnumWindows((h, l) => { if (IsWindowVisible(h) && Title(h).StartsWith(prefix)) { found = h; return false; } return true; }, IntPtr.Zero);
    return found;
  }
  public static IntPtr Fg() { IntPtr f = GetForegroundWindow(); IntPtr r = GetAncestor(f, 3); return r == IntPtr.Zero ? f : r; }
  public static bool Above(IntPtr a, IntPtr b) {
    for (IntPtr h = GetWindow(a, 3); h != IntPtr.Zero; h = GetWindow(h, 3)) if (h == b) return false;
    return true;
  }
  [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] static extern bool AttachThreadInput(uint a, uint b, bool attach);
  [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
  // give the focus back to w (a background process has to attach to the foreground thread for that)
  public static void GiveFocus(IntPtr w) {
    uint pid; uint t = GetWindowThreadProcessId(GetForegroundWindow(), out pid), me = GetCurrentThreadId();
    bool a = t != 0 && t != me && AttachThreadInput(me, t, true);
    SetForegroundWindow(w);
    if (a) AttachThreadInput(me, t, false);
  }
}
'@
$NOACT = 0x13   # SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE

function Stop-TestEdge {
  Get-CimInstance Win32_Process -Filter "Name='msedge.exe'" | Where-Object { $_.CommandLine -like '*autoaccept-edge-test-profile*' } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
}
function New-Lines { $l = @(Get-Content $log -Encoding UTF8); $new = $l | Select-Object -Skip $script:seen; $script:seen = $l.Count; $new }

Stop-TestEdge
Start-Sleep -Milliseconds 800
if ([IO.Directory]::Exists($profile)) { try { [IO.Directory]::Delete($profile, $true) } catch { } }

$env:AUTOACCEPT_INSTANCE = 'test'
$running = Get-CimInstance Win32_Process -Filter "Name='AutoAccept.exe'" | Where-Object { $_.CommandLine -like "*$(Split-Path $cfg -Leaf)*" }
if (-not $running) { & $exe --config $cfg --startup; Start-Sleep -Seconds 2 }
if (-not (Test-Path $log)) { New-Item -ItemType File $log | Out-Null }
$script:seen = @(Get-Content $log).Count
$startLine = $script:seen

# Outside every screen, so the test doesn't cover what you're doing.
$minX = ([System.Windows.Forms.Screen]::AllScreens | ForEach-Object { $_.Bounds.X } | Measure-Object -Minimum).Minimum
$pos = "--window-position=$($minX - 1700),40"
$url = ([Uri]$page).AbsoluteUri
$common = @("--user-data-dir=`"$profile`"", '--no-first-run', '--no-default-browser-check', '--disable-sync',
  '--disable-background-timer-throttling', '--disable-renderer-backgrounding', '--disable-backgrounding-occluded-windows',
  '--disable-features=CalculateNativeWinOcclusion', '--window-size=900,760', $pos)

function Start-Plan($plan, $leadSec) {
  $t0 = [DateTimeOffset]::UtcNow.AddSeconds($leadSec).ToUnixTimeMilliseconds()
  $script:yours = [TW]::Fg()
  Start-Process $edge -ArgumentList ($common + @("--app=$url#$plan@$t0"))
  $h = [IntPtr]::Zero
  for ($i = 0; $i -lt 40 -and $h -eq [IntPtr]::Zero; $i++) { Start-Sleep -Milliseconds 250; $h = [TW]::Find("AutoAccept Test $plan") }
  if ($h -eq [IntPtr]::Zero) { throw "test window for '$plan' did not open" }
  Start-Sleep -Milliseconds 800
  # Edge activates a new app window: hand the focus back to the window you were in.
  for ($i = 0; $i -lt 5 -and [TW]::Fg() -eq $h -and $script:yours -ne [IntPtr]::Zero; $i++) {
    [TW]::GiveFocus($script:yours); Start-Sleep -Milliseconds 300
  }
  $r = New-Object TW+RECT; [TW]::GetWindowRect($h, [ref]$r) | Out-Null
  "test window '$plan' at $($r.L),$($r.T) ($($r.R - $r.L)x$($r.B - $r.T))"
  $h
}

# ---------------------------------------------------------------- part 1: cards
$cardsOk = $true
if ($Only -ne 'focus') {
  $h1 = Start-Plan $cardsPlan 6
  $h1 = $h1[-1]
  $deadline = (Get-Date).AddSeconds(90)
  do { Start-Sleep -Milliseconds 300; $t1 = [TW]::Title($h1) } until ($t1 -like '*DONE*' -or (Get-Date) -gt $deadline)
  "cards: $t1"
  $cardsOk = $t1 -match 'ok=8 bad=0'
  Stop-TestEdge
  Start-Sleep -Seconds 1
}
$focusOk = $true
if ($Only -ne 'cards') {

# ---------------------------------------------------------------- part 2: focus guard
$h2 = Start-Plan 'focus' 7
$h2 = $h2[-1]
Start-Sleep -Milliseconds 1500
# Put the test window behind your window.
[TW]::SetWindowPos($h2, [IntPtr]1, 0, 0, 0, 0, $NOACT) | Out-Null
$user = [TW]::Fg()
"your window at the start: '$([TW]::Title($user))'"
$focusNotes = @()
if ($user -eq $h2 -or $user -eq [IntPtr]::Zero) { $focusNotes += 'inconclusive: the test window is the active one'; $focusOk = $false }

$deadline = (Get-Date).AddSeconds(50)
$raised = $false; $restored = $false; $minimizedForC = $false
do {
  Start-Sleep -Milliseconds 30
  foreach ($line in New-Lines) {
    if ($line -match '\sFOCUS\s') { $focusNotes += "log: " + ($line -replace '^\S+ (\S+)\s+', '$1 ') }
    if (-not $minimizedForC -and $line -match '\sPENDING\s' -and $line -like '*c.cs*') {
      [TW]::ShowWindow($h2, 7) | Out-Null; $minimizedForC = $true          # minimized while it counts down
    }
    if ($line -match '\sACCEPT\s' -and $line -like '*b.cs*' -and -not $raised) {
      [TW]::SetWindowPos($h2, [IntPtr]::Zero, 0, 0, 0, 0, $NOACT) | Out-Null   # HWND_TOP: "came forward" without activation
      $raised = $true; $raisedAt = Get-Date
    }
    if ($line -match '\sACCEPT\s' -and $line -like '*c.cs*' -and -not $restored) {
      [TW]::ShowWindow($h2, 4) | Out-Null                                   # SW_SHOWNOACTIVATE: "un-minimized itself"
      $restored = $true; $restoredAt = Get-Date
    }
  }
  if ($raised -and -not $checkB -and ((Get-Date) - $raisedAt).TotalMilliseconds -gt 700) {
    $now = [TW]::Fg()   # you may have switched windows meanwhile: judge against the one in front now
    $checkB = $true; $bBack = $now -ne $h2 -and -not [TW]::Above($h2, $now)
    $focusNotes += "b.cs: raised after the click -> back behind your window ('$([TW]::Title($now))'): $bBack"
  }
  if ($restored -and -not $checkC -and ((Get-Date) - $restoredAt).TotalMilliseconds -gt 700) {
    $checkC = $true; $cBack = [TW]::IsIconic($h2)
    $focusNotes += "c.cs: restored after the click -> minimized again: $cBack"
  }
  $t2 = [TW]::Title($h2)
} until (($t2 -like '*DONE*' -and $checkB -and $checkC) -or (Get-Date) -gt $deadline)
foreach ($line in New-Lines) { if ($line -match '\sFOCUS\s') { $focusNotes += "log: " + ($line -replace '^\S+ (\S+)\s+', '$1 ') } }
"focus: $t2"
$focusNotes
if (-not ($bBack -and $cBack)) { $focusOk = $false }
}

"---- log ----"
Get-Content $log -Encoding UTF8 | Select-Object -Skip $startLine | ForEach-Object {
  if ($_ -match '^\S+ (\S+)\s+([A-Z]+)\s+(.*?)(  \| window:.*)?$') {
    "{0} {1,-8} {2}" -f $Matches[1], $Matches[2], $Matches[3].Substring(0, [Math]::Min(150, $Matches[3].Length))
  }
}
Stop-TestEdge
& $exe --config $cfg --quit
$env:AUTOACCEPT_INSTANCE = $null
if ($cardsOk -and $focusOk) { "PASSED"; exit 0 } else { "FAILED (cards ok: $cardsOk, focus ok: $focusOk)"; exit 1 }
