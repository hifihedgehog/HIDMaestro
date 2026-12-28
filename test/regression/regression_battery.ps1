<#
.SYNOPSIS
  Regression battery for HIDMaestro.

.DESCRIPTION
  Drives HIDMaestroTest.exe through single-controller and
  multi-controller create/swap/remove sequences (S01 to S23) and runs the
  probe programs under test\probes (S24 and up). After every scenario,
  verifies that no HIDMaestro PnP devnodes are left in the PRESENT
  state. PHANTOM is fine: it's registry residue with no live devnode.
  A single PRESENT leftover means a real consumer (XInput, WGI,
  RawInput, SDL3) would still see a controller that should have been
  torn down.

  Catches the symptom that v1.1.31 fixed (SwDeviceLifetimeParentPresent
  resurrection after DIF_REMOVE) plus future regressions in the same
  area: incorrect handle tracking, missing teardown call sites,
  cross-controller leaks during multi-slot swaps, etc.

  Another program that embeds HIDMaestro holds the battery back: each
  scenario waits for it to exit, and a scenario during which one
  appeared prints [RERUN] and runs again once it has gone
  (HMForeign.cs). Load and other programs never hold a scenario back.

  A skip fails its scenario unless test\regression\README.md lists it as
  by design, or as a part that does not qualify on a machine lacking
  what it needs, which the battery reads and lists before the first
  scenario. It starts no scenario while the machine lacks something a
  selected scenario needs that can be staged or set ("Expected skips").

  Exit code: 0 if every scenario PASSED, 1 if any scenario FAILED, 2 if
  the machine lacks what a selected scenario needs and none ran.

.PARAMETER Exe
  Path to HIDMaestroTest.exe. Defaults to the Release build relative
  to the repo root.

.PARAMETER Backend
  Auto (the default), Umdf2 or Usbip: the backend the run asks for.
  Auto changes nothing, so each create resolves as a program that names
  no backend does, and an HIDMAESTRO_BACKEND already in the environment
  stays in force. Umdf2 or Usbip sets HIDMAESTRO_BACKEND for every
  process the battery starts, which makes Auto resolve to that backend in
  each probe, and passes --backend to the test app, whose contexts then
  ask for it. The log starts with what Auto resolves to on this machine,
  the override in force, and the backend each profile of S01 to S23
  resolves to.

.PARAMETER BenchLockHeld
  The caller already holds the machine's bench lock (the named mutex
  Global\HIDMaestro.Bench) for the whole run. Without it the battery
  takes the lock itself before the first scenario and keeps it to the
  end, waiting up to 60 minutes for another holder.

.PARAMETER Filter
  Run only scenarios whose name matches this wildcard. Useful when
  iterating on a specific scenario. Default: '*' (all).

.PARAMETER StopOnFailure
  Stop at the first scenario that fails, report it, and skip the rest.
  The release gate (scripts\pre-tag-validate.cmd) runs with it.

.PARAMETER NoScreenGuard
  Do not cover the desktop of the signed-in user. Without it, a battery
  in session 0 beside an unlocked desktop starts test\probes\screen_guard
  in that session: a dark window over every monitor that keeps what the
  scenarios' controllers, touchscreens and keyboards send away from the
  taskbar and the open programs. A battery in the user's own session
  never starts it.

.PARAMETER KeepLogs
  If set, do NOT clear teardown_diag.log before the run; append.
  Default: clear before each run for a clean per-run log.

.PARAMETER Verbose
  Print every command sent to the test app and every state snapshot.

.EXAMPLE
  ./regression_battery.ps1
  Runs all scenarios.

.EXAMPLE
  ./regression_battery.ps1 -Filter 'S08*' -Verbose
  Runs only the S08 scenario with verbose output.

.NOTES
  Requires elevation. Run from an already-elevated PowerShell so the
  test app does not re-launch (which would orphan the stdin pipe).
#>
[CmdletBinding()]
param(
    [string]$Exe,
    [string]$Filter = '*',
    [switch]$StopOnFailure,
    [switch]$KeepLogs,
    [ValidateSet('Auto', 'Umdf2', 'Usbip')][string]$Backend = 'Auto',
    [switch]$BenchLockHeld,
    [switch]$NoScreenGuard
)

$ErrorActionPreference = 'Stop'

# Resolve script directory robustly. $PSScriptRoot may be empty in some
# invocation contexts (e.g. -File on certain PowerShell hosts).
$scriptDir = if ($PSScriptRoot) {
    $PSScriptRoot
} elseif ($MyInvocation.MyCommand.Path) {
    Split-Path -Parent $MyInvocation.MyCommand.Path
} else {
    $PWD.Path
}

# The architecture of this machine, x64 or arm64. The test app, the probes
# and the smoke apps the battery runs are built for it. The operating
# system's architecture is read, not this process's, so a PowerShell host
# that runs under emulation still picks the machine's own build.
function Get-MachineArch {
    if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq [System.Runtime.InteropServices.Architecture]::Arm64) { 'arm64' } else { 'x64' }
}

if (-not $Exe) {
    $Exe = Join-Path $scriptDir ('..\bin\Release\net10.0-windows10.0.26100.0\win-' + (Get-MachineArch) + '\HIDMaestroTest.exe')
}

# The machine a PE image is built for: the Machine field of its file
# header, 0x8664 for x64, 0xAA64 for ARM64, 0x14C for an AnyCPU assembly.
function Get-PeMachine {
    param([string]$Path)
    $fs = [IO.File]::OpenRead($Path)
    try {
        $br = New-Object IO.BinaryReader($fs)
        $fs.Position = 0x3C
        $fs.Position = $br.ReadInt32() + 4
        return [int]$br.ReadUInt16()
    } finally { $fs.Dispose() }
}
function Get-PeMachineName {
    param([int]$Machine)
    switch ($Machine) { 0x8664 { 'x64' } 0xAA64 { 'arm64' } 0x14C { 'AnyCPU (x86)' } default { '0x{0:X4}' -f $Machine } }
}

# ====================================================================
#  Setup
# ====================================================================

if (-not (Test-Path $Exe)) {
    Write-Error "HIDMaestroTest.exe not found at: $Exe"
    exit 2
}

# Verify elevation. HIDMaestroTest re-launches if not, breaking stdin.
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Error "This script must run elevated. PadForge-style stdin-driven swaps require an already-admin process so the test app does NOT re-launch (which would orphan the stdin pipe). Re-run via 'sudo --inline pwsh -File ...' or an Administrator console."
    exit 2
}

# Xbox Game Bar on the console desktop. The battery presses the Xbox button
# of virtual Xbox controllers, and where that button opens Game Bar, its
# controller bar comes up and holds the controllers' input until it closes:
# other programs then read none, and every input check fails until some
# later press closes the bar. Only a signed-in console user runs Game Bar,
# and UseNexusForGameBarEnabled = 0 in that user's GameBar key keeps the
# button from opening it.
function Get-GameBarButtonUser {
    $console = (Get-CimInstance Win32_ComputerSystem -ErrorAction SilentlyContinue).UserName
    if (-not $console) { return $null }
    try { $sid = (New-Object System.Security.Principal.NTAccount($console)).Translate([System.Security.Principal.SecurityIdentifier]).Value }
    catch { return $null }
    $key = Get-ItemProperty -LiteralPath "Registry::HKEY_USERS\$sid\Software\Microsoft\GameBar" -ErrorAction SilentlyContinue
    if ($key -and ($key.PSObject.Properties.Name -contains 'UseNexusForGameBarEnabled') -and $key.UseNexusForGameBarEnabled -eq 0) { return $null }
    if (-not (Get-AppxPackage -User $sid -Name Microsoft.XboxGamingOverlay -ErrorAction SilentlyContinue)) { return $null }
    return $console
}
$gameBarUser = Get-GameBarButtonUser
if ($gameBarUser) {
    Write-Host "XBOX GAME BAR OPENS ON A CONTROLLER'S XBOX BUTTON for $gameBarUser, the console user: refusing to run." -ForegroundColor Red
    Write-Host 'The battery presses that button on virtual Xbox controllers. While the Game Bar controller bar it opens is up, other programs read no input from the controllers, and the input checks fail.' -ForegroundColor Red
    Write-Host "Turn the button off for that user, then run again. Signed in as $gameBarUser`:" -ForegroundColor Yellow
    Write-Host '  reg add HKCU\Software\Microsoft\GameBar /v UseNexusForGameBarEnabled /t REG_DWORD /d 0 /f' -ForegroundColor Yellow
    exit 2
}

# The machine's bench lock: one live run at a time on a test machine. The
# battery holds it from here to its exit, which releases it. -BenchLockHeld
# is checked: a lock this process takes at once was held by nobody, so the
# battery keeps it and says so.
$script:BenchLock = New-Object System.Threading.Mutex($false, 'Global\HIDMaestro.Bench')
if ($BenchLockHeld) {
    $free = $false
    try { $free = $script:BenchLock.WaitOne(0) } catch [System.Threading.AbandonedMutexException] { $free = $true }
    if ($free) {
        Write-Host '-BenchLockHeld was passed, but nobody held the bench lock (Global\HIDMaestro.Bench): the battery took it and holds it for its run' -ForegroundColor Yellow
    } else {
        Write-Host 'Bench lock (Global\HIDMaestro.Bench): held by the caller'
    }
} else {
    $got = $false
    try {
        $got = $script:BenchLock.WaitOne(0)
        if (-not $got) {
            Write-Host 'waiting for the bench lock (Global\HIDMaestro.Bench), which another run holds'
            $got = $script:BenchLock.WaitOne([TimeSpan]::FromMinutes(60))
        }
    } catch [System.Threading.AbandonedMutexException] { $got = $true }
    if (-not $got) {
        Write-Error 'The bench lock (Global\HIDMaestro.Bench) stayed held for 60 minutes: another run holds this machine.'
        exit 2
    }
}

# The backend the run asks for. Umdf2 and Usbip go to every process the
# battery starts through HIDMAESTRO_BACKEND, which the SDK reads once per
# process as what Auto resolves to, and to the test app as --backend. The
# first line says which, so a run on an override never reads as a run on
# the machine's own backend.
Write-Host ('Battery backend: ' + $Backend + $(if ($Backend -eq 'Auto') { $(if ($env:HIDMAESTRO_BACKEND) { ', with HIDMAESTRO_BACKEND=' + $env:HIDMAESTRO_BACKEND + ' from the environment' } else { ', the machine''s own' }) } else { ', HIDMAESTRO_BACKEND set to ' + $Backend.ToLowerInvariant() + ' for every process' }))
if ($Backend -ne 'Auto') {
    [Environment]::SetEnvironmentVariable('HIDMAESTRO_BACKEND', $Backend.ToLowerInvariant(), 'Process')
}
$script:AppBackend = $Backend.ToLowerInvariant()

# CM_Locate P/Invoke. Only reliable way to know if a devnode is actually
# PRESENT in the PnP tree (vs PHANTOM = registry-only, vs GONE = neither).
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public class CMxz {
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    public static extern int CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);
}
"@ -ErrorAction SilentlyContinue

# Other programs that embed HIDMaestro (HMForeign.cs).
Add-Type -Path (Join-Path $scriptDir 'HMForeign.cs')

if (-not $KeepLogs) {
    $diagLog = Join-Path $env:TEMP 'HIDMaestro\teardown_diag.log'
    if (Test-Path $diagLog) { Remove-Item $diagLog -Force }
}

# -- Probe DLL freshness gate --------------------------------------------
# Probes (S24-S26) reference HIDMaestro.Core via ProjectReference. If a
# probe was last built against an older SDK version, its bin/ carries a
# stale HIDMaestro.Core.dll and the probe runs against THAT stale
# managed code -- a false PASS that proves nothing about the SDK
# version we're shipping. All probe consumers use the RID-agnostic
# build output (plain `dotnet build`), the same flavor the SDK project
# emits, so content hashes are directly comparable. Two checks, and
# BOTH must pass:
#   1. AssemblyVersion vs Directory.Build.props <Version> (catches
#      cross-release staleness, works in release bundles too).
#   2. Content hash vs the SDK project's current build output (2026-07-21
#      audit: the version check alone is blind to SAME-version rebuilds,
#      which is every intra-release iteration. A battery ran a probe
#      carrying a same-version SDK from before that day's fixes and
#      silently exercised the old code, including full-deploying the old
#      embedded driver mid-battery. Deterministic compilation makes
#      content equality the correct freshness bar; source-tree only).
# Refuse to start the battery on any mismatch, naming the offenders so
# the recipe `dotnet build` command line is obvious.
$repoRoot   = Resolve-Path (Join-Path $scriptDir '..\..') -EA SilentlyContinue
$buildPropsPath = if ($repoRoot) { Join-Path $repoRoot 'Directory.Build.props' } else { $null }
# Source-tree-only gate. When the harness is shipped inside a release
# bundle alongside HIDMaestroTest (no source checkout), there is no
# Directory.Build.props to read; skip the version check rather than
# fail a release-bundle run.
$buildProps = if ($buildPropsPath -and (Test-Path $buildPropsPath)) {
    Get-Content $buildPropsPath -Raw
} else { '' }
$verRegex   = [regex]'<Version>([0-9.]+)</Version>'
$verMatch   = $verRegex.Match($buildProps)
if ($verMatch.Success) {
    $expectedVer = [Version]($verMatch.Groups[1].Value + '.0')
    # Every probe's own build output, found rather than listed. The list
    # this replaced missed 31 of the 89 probes, and one of those left
    # stale would run whatever SDK it was last built with. Copies a probe
    # keeps in a folder of its own (sandbox\, tool\, variant\) sit below
    # this path and are not read here. The sandbox and tool copies, and the
    # NativeAOT and single-file publishes, come from the same build as the
    # probe's own copy, and build_info_check's variant\ is a different build
    # of the SDK on purpose.
    $probePaths = @(Get-ChildItem -LiteralPath (Join-Path $scriptDir '..\probes') -Directory -ErrorAction SilentlyContinue |
        ForEach-Object { Join-Path $_.FullName 'bin\Release\net10.0-windows10.0.26100.0\HIDMaestro.Core.dll' })
    # Canonical SDK output for the content-hash check. Source tree only:
    # a release bundle carries no sdk/ build output, and the version
    # check above still guards that case.
    $sdkDllPath = if ($repoRoot) {
        Join-Path $repoRoot 'sdk\HIDMaestro.Core\bin\Release\net10.0-windows10.0.26100.0\HIDMaestro.Core.dll'
    } else { $null }
    $sdkHash = if ($sdkDllPath -and (Test-Path $sdkDllPath)) {
        (Get-FileHash -LiteralPath $sdkDllPath -Algorithm SHA256).Hash
    } else { $null }

    $stale = @()
    # Each probe built for the target architecture must match this
    # machine: its app host and its own assembly. PlatformTarget is not an
    # input of the compile step, so building one tree for x64 and then for
    # arm64 can leave an x64 assembly beside an arm64 app host. A probe
    # whose project pins another architecture is not one the battery runs.
    $wantMachine = if ((Get-MachineArch) -eq 'arm64') { 0xAA64 } else { 0x8664 }
    $wrongArch = @()
    foreach ($dir in @(Get-ChildItem -LiteralPath (Join-Path $scriptDir '..\probes') -Directory -ErrorAction SilentlyContinue)) {
        $proj = Get-ChildItem -LiteralPath $dir.FullName -Filter *.csproj -ErrorAction SilentlyContinue | Select-Object -First 1
        if (-not $proj) { continue }
        $text = Get-Content -LiteralPath $proj.FullName -Raw
        if ($text -notmatch '<PlatformTarget>\$\(HMTargetArchitecture\)</PlatformTarget>') { continue }
        $asm = if ($text -match '<AssemblyName>([^<]+)</AssemblyName>') { $Matches[1] } else { [IO.Path]::GetFileNameWithoutExtension($proj.Name) }
        $out = Join-Path $dir.FullName 'bin\Release\net10.0-windows10.0.26100.0'
        foreach ($f in @("$asm.exe", "$asm.dll")) {
            $path = Join-Path $out $f
            if (-not (Test-Path -LiteralPath $path)) { continue }
            $m = Get-PeMachine $path
            if ($m -ne $wantMachine) { $wrongArch += [PSCustomObject]@{ Probe = $dir.Name; Path = $path; Machine = $m } }
        }
    }
    if ($wrongArch.Count -gt 0) {
        Write-Host ('PROBES BUILT FOR ANOTHER ARCHITECTURE: refusing to run on this ' + (Get-MachineArch) + ' machine:') -ForegroundColor Red
        foreach ($w in $wrongArch) {
            Write-Host ('  ' + $w.Probe + ': ' + $w.Path + ' is ' + (Get-PeMachineName $w.Machine)) -ForegroundColor Red
        }
        Write-Host 'Build each architecture in a tree of its own (test\regression\README.md, "Building for ARM64").' -ForegroundColor Yellow
        exit 2
    }
    foreach ($p in $probePaths) {
        $resolved = [System.IO.Path]::GetFullPath($p)
        if (-not (Test-Path $resolved)) {
            # Probe not built. The S24-S26 scenarios already fail with a
            # clear "build the probe" exception, so don't double-error
            # here. This gate is specifically for STALE probes.
            continue
        }
        $actualVer = [System.Reflection.AssemblyName]::GetAssemblyName($resolved).Version
        if ($actualVer -ne $expectedVer) {
            $stale += [PSCustomObject]@{ Path = $resolved; Have = "v$actualVer"; Want = "v$expectedVer" }
        }
        elseif ($sdkHash) {
            $probeHash = (Get-FileHash -LiteralPath $resolved -Algorithm SHA256).Hash
            if ($probeHash -ne $sdkHash) {
                $stale += [PSCustomObject]@{ Path = $resolved
                    Have = "hash $($probeHash.Substring(0,12))..."
                    Want = "hash $($sdkHash.Substring(0,12))... (current SDK build)" }
            }
        }
    }
    if ($stale.Count -gt 0) {
        Write-Host "STALE PROBE BINARIES -- refusing to run with mismatched HIDMaestro.Core:" -ForegroundColor Red
        foreach ($s in $stale) {
            Write-Host ("  " + $s.Path) -ForegroundColor Red
            Write-Host ("    have $($s.Have), want $($s.Want)") -ForegroundColor Red
        }
        Write-Host ""
        Write-Host "Rebuild each named probe from repo root, e.g.:" -ForegroundColor Yellow
        Write-Host "  dotnet build test\probes\<probe_dir> -c Release" -ForegroundColor Yellow
        Write-Host "(scripts\pre-tag-validate.cmd does this for the whole set automatically)" -ForegroundColor Yellow
        exit 2
    }
}

# Ensure HIDMAESTRO_DIAG=1 in the spawned process's environment so the
# diag log captures every teardown step. Helps post-mortem when a
# scenario fails. Set Process-scope so child processes inherit.
[Environment]::SetEnvironmentVariable('HIDMAESTRO_DIAG', '1', 'Process')

# Profile palette. Covers the main teardown paths AND the diverse
# controller families consumers actually deploy (per PadForge usage):
# Xbox 360 wired, Xbox Series Bluetooth, DualSense, Switch Pro, plus a
# PadForge-style custom profile authored via the SDK's HMProfileBuilder
# + HidDescriptorBuilder API surface.
$Profiles = @{
    Xbox360       = 'xbox-360-wired'           # non-xinputhid: XUSB SwDevice companion, HID SwDevice below it
    XboxBT        = 'xbox-series-xs-bt'        # xinputhid: SwDevice gamepad parent
    XboxOneBT     = 'xbox-one-s-bt'            # xinputhid: alternate xinputhid-INF match
    XboxEliteBT   = 'xbox-elite-v2-bt'         # xinputhid: third xinputhid-INF match
    DualSense     = 'dualsense'                # Sony PS5, plain HID, no companions
    DualSenseBT   = 'dualsense-bt'             # Sony PS5 BT, plain HID, no companions
    SwitchPro     = 'switch-pro'               # Nintendo, plain HID, no companions
    Custom        = 'padforge-custom'          # PadForge-style custom (BEEF:F000), built via HMProfileBuilder+HidDescriptorBuilder
    UsbipComposite = 'dualsense-composite'     # USB/IP: audio and HID interfaces on one USB device
    UsbipSingle    = 'steam-controller-2'      # USB/IP: one HID interface
}

# Author a PadForge-style custom profile JSON to a temp dir so the test
# app can load it via --profile-dir and the regression battery can swap
# to/from it like any embedded profile. Mirrors PadForge's
# HMaestroProfileCatalog.BuildCustomProfile (BEEF:F000, 2x16-bit sticks
# + 2x8-bit triggers + hat + 11 buttons), authored via the SDK's public
# HidDescriptorBuilder + HMProfileBuilder API surface.
$customProfileDir = Join-Path $env:TEMP 'HIDMaestro-regression-custom'
if (Test-Path $customProfileDir) { Remove-Item -Recurse -Force $customProfileDir }
$null = & $Exe make-custom-profile $customProfileDir 2>&1
if ($LASTEXITCODE -ne 0 -or -not (Test-Path (Join-Path $customProfileDir 'padforge-custom.json'))) {
    Write-Error "make-custom-profile failed; cannot run custom-profile scenarios. Build the test app from this branch first."
    exit 2
}

# What this run's creates resolve to, from the test app's own SDK: what
# Auto picks on this machine, the override in force, and the backend of
# each profile S01 to S23 create, under the test app's backend and under
# Auto (S17's USB/IP pass asks for Auto). A profile whose create would be
# refused prints the exception, and a scenario that creates it fails with
# that exception.
function Read-HMBackends {
    param([string]$AppBackend)
    $ids = @($Profiles.Values) + @('xbox-360-arcade-stick')
    # A line on stderr is no error of the run's: under Stop, PowerShell 5.1
    # would throw it before the check below names what went wrong.
    $ErrorActionPreference = 'Continue'
    $all = @(& $Exe backend --backend $AppBackend --profile-dir $customProfileDir @ids 2>&1 | ForEach-Object { "$_" })
    $lines = @($all | Where-Object { $_ -like '`[BACKEND`]*' })
    if ($lines.Count -eq 0) { foreach ($l in $all) { Write-Host ('  ' + $l) } }
    $map = @{}
    foreach ($l in $lines) {
        if ($l -match '^\[BACKEND\] profile (\S+) (Umdf2|Usbip)$') { $map[$Matches[1]] = $Matches[2] }
        elseif ($l -match '^\[BACKEND\] profile (\S+) (.+)$') { $map[$Matches[1]] = $Matches[2] }
    }
    return @{ Lines = $lines; Map = $map }
}
$script:Resolved = @{}
$hdr = Read-HMBackends $script:AppBackend
if ($hdr.Lines.Count -eq 0) {
    Write-Error "HIDMaestroTest backend printed nothing. Build the test app from this branch first."
    exit 2
}
Write-Host ('Machine: ' + (Get-MachineArch) + ', ' + $env:COMPUTERNAME)
Write-Host ('Backend asked for: ' + $Backend + ', HIDMAESTRO_BACKEND ' + $(if ($env:HIDMAESTRO_BACKEND) { $env:HIDMAESTRO_BACKEND } else { 'not set' }))
foreach ($l in $hdr.Lines) { Write-Host ('  ' + $l) }
$script:Resolved[$script:AppBackend] = $hdr.Map
if ($script:AppBackend -ne 'auto') { $script:Resolved['auto'] = (Read-HMBackends 'auto').Map }

# ====================================================================
#  Helpers
# ====================================================================

function Get-DevnodeState {
    param([string]$InstanceId)
    $devInst = [uint32]0
    $present = [CMxz]::CM_Locate_DevNodeW([ref]$devInst, $InstanceId, [uint32]0)
    if ($present -eq 0) { return 'PRESENT' }
    $phantom = [CMxz]::CM_Locate_DevNodeW([ref]$devInst, $InstanceId, [uint32]1)
    if ($phantom -eq 0) { return 'PHANTOM' }
    return 'GONE'
}

# Get-HMPresentDevnodes and Get-HMLeftovers: every HIDMaestro controller
# devnode in the PRESENT state, proved by its hardware ID under any
# enumerator, and what a scenario left of them. devnode_owner_check.ps1
# checks both offline.
. (Join-Path $scriptDir 'HMDevnodes.ps1')
# The owner records' USB instance ids, kept from now to the end of the run
# (HMDevnodes.ps1).
[HMDevnodeReader]::StartOwnerWatch()

function Start-HMTestProcess {
    param(
        [string[]]$ProfileIds,
        [int]$RateHz = 30,  # low rate to minimize noise + CPU during regression run
        # The test app's --backend: the run's, unless a scenario asks for
        # Auto for profiles only the USB/IP backend presents.
        [string]$AppBackend = $script:AppBackend
    )
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $Exe
    # Always pass --profile-dir so the custom profile is loadable in any
    # scenario, whether or not it actually references it.
    # --no-navigation: the frames keep changing, and nothing in them moves
    # the focus of a window or presses a button, since a person can be using
    # this desktop. No scenario reads what the app sends.
    $psi.Arguments = "emulate --no-navigation --backend $AppBackend --rate-hz $RateHz --profile-dir `"$customProfileDir`" " + ($ProfileIds -join ' ')
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    # Inherit HIDMAESTRO_DIAG so the test app logs every teardown.
    $psi.EnvironmentVariables['HIDMAESTRO_DIAG'] = '1'
    # Silence per-packet OutputReceived prints. Without this, Windows-fired
    # Guide-haptic / XInput rumble updates accumulate ~150 bytes each in the
    # test app's stdout pipe; the harness only drains stdout inside Send-Cmd,
    # so the 4 KB pipe buffer fills within seconds across Sleep-Scaled
    # windows. The next Console.WriteLine in the test app then blocks
    # indefinitely on the full pipe, manifesting as a 3-minute gap between
    # quit and cleanup: long enough to trigger Stop-HMTestProcess KILL
    # before kernel teardown can run, leaving SwD-companion devnodes that
    # the kernel re-enumerates from the surviving registry hive (the
    # S07/S19/S20 leftover pattern, 2026-05-01).
    $psi.EnvironmentVariables['HIDMAESTRO_QUIET'] = '1'

    # Async stdout drain. Per research + empirical (Win11 26200 + PS 5.1):
    #   - Register-ObjectEvent -Action deadlocks (action runs in runspace
    #     queue; Send-Cmd's blocking wait starves the queue).
    #   - PowerShell scriptblock cast to [DataReceivedEventHandler] CRASHES
    #     when fired from ThreadPool (PSMethod/runspace mismatch).
    # Working pattern: Add-Type a C# class whose method matches the event
    # delegate signature; bind it via [Delegate]::CreateDelegate. The
    # handler then runs purely in CLR ThreadPool space, never touching
    # PowerShell's runspace, so it cannot deadlock OR crash.
    if (-not ('HMRegression.HMDrain' -as [type])) {
        Add-Type -TypeDefinition @'
namespace HMRegression {
    public class HMDrain {
        public System.Collections.Concurrent.ConcurrentQueue<string> Queue =
            new System.Collections.Concurrent.ConcurrentQueue<string>();
        public System.Threading.ManualResetEventSlim Signal =
            new System.Threading.ManualResetEventSlim(false);
        public void OnLine(object sender, System.Diagnostics.DataReceivedEventArgs e) {
            if (e.Data != null) {
                Queue.Enqueue(e.Data);
                Signal.Set();
            }
        }
    }
}
'@ -ErrorAction SilentlyContinue
    }
    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    $proc.EnableRaisingEvents = $true
    $drain = New-Object HMRegression.HMDrain
    $delegateType = [System.Diagnostics.DataReceivedEventHandler]
    $miOnLine = $drain.GetType().GetMethod('OnLine')
    $delegate = [System.Delegate]::CreateDelegate($delegateType, $drain, $miOnLine)
    $proc.add_OutputDataReceived($delegate)
    Add-Member -InputObject $proc -MemberType NoteProperty -Name HMDrain -Value $drain -Force
    # What the app reports of its slots ([SLOT] lines) and the errors it
    # reports ([ERROR] lines), read by Receive-HMAppLine.
    Add-Member -InputObject $proc -MemberType NoteProperty -Name HMSlots -Value @{} -Force
    Add-Member -InputObject $proc -MemberType NoteProperty -Name HMErrors -Value (New-Object System.Collections.Generic.List[string]) -Force
    Add-Member -InputObject $proc -MemberType NoteProperty -Name HMExpect -Value $script:Resolved[$AppBackend] -Force
    $null = $proc.Start()
    $proc.BeginOutputReadLine()
    # Stderr async-drain via Task is fine; we don't read stderr.
    $null = $proc.StandardError.ReadToEndAsync()
    return $proc
}

# One line of the test app's stdout. [ACK] ends a command and returns
# true. [SLOT] records a slot's profile, backend and device, or its
# removal, and [ERROR] a step that failed.
function Receive-HMAppLine {
    param([System.Diagnostics.Process]$Proc, [string]$Line)
    $t = $Line.Trim()
    if ($t -eq '[ACK]') { return $true }
    if ($null -eq $Proc.HMSlots) { return $false }
    if ($t -match '^\[SLOT\] (\d+) removed$') {
        $Proc.HMSlots.Remove([int]$Matches[1])
    } elseif ($t -match '^\[SLOT\] (\d+) (\S+) (Umdf2|Usbip) ?(.*)$') {
        $slot = @{ Profile = $Matches[2]; Backend = $Matches[3]; Instance = $null; Usb = $null; Port = 0 }
        $idx = [int]$Matches[1]
        foreach ($kv in ($Matches[4] -split ' ')) {
            $pair = $kv -split '=', 2
            if ($pair.Count -ne 2 -or $pair[1] -eq '-') { continue }
            if ($pair[0] -eq 'instance') { $slot.Instance = $pair[1] }
            elseif ($pair[0] -eq 'usb') { $slot.Usb = $pair[1] }
            elseif ($pair[0] -eq 'port') { $slot.Port = [int]$pair[1] }
        }
        $Proc.HMSlots[$idx] = $slot
    } elseif ($t.StartsWith('[ERROR] ')) {
        $Proc.HMErrors.Add($t.Substring(8))
    }
    return $false
}

# Every line the test app has written that no one read yet. Output read
# asynchronously can still arrive after the process has exited, so for an
# exited app the read goes on until no line has come for 200 ms, at most
# 2 s.
function Read-HMAppLines {
    param([System.Diagnostics.Process]$Proc)
    if (-not $Proc.HMDrain) { return }
    $line = $null
    while ($Proc.HMDrain.Queue.TryDequeue([ref]$line)) { $null = Receive-HMAppLine -Proc $Proc -Line $line }
    if (-not $Proc.HasExited) { return }
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $quiet = [System.Diagnostics.Stopwatch]::StartNew()
    while ($quiet.ElapsedMilliseconds -lt 200 -and $sw.ElapsedMilliseconds -lt 2000) {
        if ($Proc.HMDrain.Queue.TryDequeue([ref]$line)) { $null = Receive-HMAppLine -Proc $Proc -Line $line; $quiet.Restart() }
        else { Start-Sleep -Milliseconds 20 }
    }
}

# The first error the test app reported, as a scenario failure.
function Assert-HMNoAppError {
    param([System.Diagnostics.Process]$Proc)
    if ($Proc.HMErrors -and $Proc.HMErrors.Count -gt 0) { throw ('HIDMaestroTest: ' + $Proc.HMErrors[0]) }
}

# What each live slot of the test app presents, against the backend it
# runs on. The slot runs on the backend this run resolves its profile to.
# On UMDF2 its devnode is a present HIDMaestro controller devnode, one of
# the SDK's hardware IDs on it. On USB/IP its USB device is present on the
# root hub of HIDMaestro's host controller and an owner record names it,
# by USB instance id or, for a persona that shares its serial, by its vhci
# port. A device still being enumerated gets the same 120 s, scaled, that
# the leftover check gives a removal.
function Assert-HMPresentation {
    param([System.Diagnostics.Process]$Proc)
    Assert-HMNoAppError $Proc
    if (-not $Proc.HMSlots -or $Proc.HMSlots.Count -eq 0) { return }
    foreach ($idx in @($Proc.HMSlots.Keys | Sort-Object)) {
        $s = $Proc.HMSlots[$idx]
        $want = if ($Proc.HMExpect) { $Proc.HMExpect[$s.Profile] } else { $null }
        if ($want -and $want -ne $s.Backend) {
            throw ('slot {0}: {1} runs on {2}, and this run resolves it to {3}' -f $idx, $s.Profile, $s.Backend, $want)
        }
        $device = if ($s.Backend -eq 'Umdf2') { $s.Instance } else { $s.Usb }
        if (-not $device -and $s.Backend -eq 'Usbip' -and $s.Port -gt 0) {
            # A persona that shares its serial has no USB instance id of its
            # own: its device is the one on its vhci port of the root hub.
            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            while (-not ($device = [HMDevnodeReader]::DeviceOnPort($s.Port))) {
                if ($sw.ElapsedMilliseconds -ge (HMScaleMs 120000)) {
                    throw ('slot {0}: {1} on Usbip: no present device on vhci port {2} of HIDMaestro''s host controller' -f $idx, $s.Profile, $s.Port)
                }
                Start-Sleep -Milliseconds 100
            }
        }
        if (-not $device) {
            throw ('slot {0}: {1} on {2} reports no device' -f $idx, $s.Profile, $s.Backend)
        }
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        while (-not ((Get-HMPresentDevnodes) -contains $device)) {
            if ($sw.ElapsedMilliseconds -ge (HMScaleMs 120000)) {
                $where = if ($s.Backend -eq 'Umdf2') { 'a present devnode with one of HIDMaestro''s controller hardware IDs' } else { 'a present USB device on HIDMaestro''s host controller that an owner record names' }
                throw ('slot {0}: {1} on {2}: {3} is not {4}' -f $idx, $s.Profile, $s.Backend, $device, $where)
            }
            Start-Sleep -Milliseconds 100
        }
    }
    if ($VerbosePreference -eq 'Continue') {
        $list = @(foreach ($idx in @($Proc.HMSlots.Keys | Sort-Object)) { '{0}={1}/{2}' -f $idx, $Proc.HMSlots[$idx].Profile, $Proc.HMSlots[$idx].Backend })
        Write-Verbose ('    [present] ' + ($list -join ' '))
    }
}

# The USB instance ids of the test app's USB/IP slots, for the settle's
# removal wait.
function Get-HMAppUsbIds {
    param([System.Diagnostics.Process]$Proc)
    if (-not $Proc.HMSlots) { return @() }
    return @(foreach ($s in $Proc.HMSlots.Values) { if ($s.Backend -eq 'Usbip' -and $s.Usb) { $s.Usb } })
}

function Send-Cmd {
    param(
        [System.Diagnostics.Process]$Proc,
        [string]$Cmd,
        [switch]$NoFlush,
        [switch]$NoWaitAck
    )
    if ($Proc.HasExited) {
        $code = $Proc.ExitCode
        Read-HMAppLines $Proc
        $why = if ($Proc.HMErrors -and $Proc.HMErrors.Count -gt 0) { ', ' + $Proc.HMErrors[0] } else { '' }
        throw ("Cannot send '" + $Cmd + "': process already exited (code " + $code + ")" + $why)
    }
    # For the next Wait-CascadeSettle's Phase A: the process, whether it
    # has acknowledged the command yet, and under -Verbose the devnodes as
    # they stand before it, so the settle can say whether it changed them.
    $script:HMSendCmdBaseline = if ($VerbosePreference -eq 'Continue') { Get-HMPresentKey } else { '' }
    $script:HMSendCmdProc = $Proc
    $script:HMSendCmdAcked = $false
    # The USB/IP devices the app's slots hold before the command, so the
    # settle can wait for Windows to remove the ones the command took away.
    # Commands sent before the settle add theirs: the settle waits for every
    # device any of them took.
    if ($null -eq $script:HMSendCmdUsbBefore) { $script:HMSendCmdUsbBefore = @() }
    $script:HMSendCmdUsbBefore = @($script:HMSendCmdUsbBefore) + @(Get-HMAppUsbIds $Proc | Where-Object { $script:HMSendCmdUsbBefore -notcontains $_ })
    $Proc.StandardInput.WriteLine($Cmd)
    if (-not $NoFlush) { $Proc.StandardInput.Flush() }
    if ($VerbosePreference -eq 'Continue') {
        Write-Host ('    [stdin] ' + $Cmd) -ForegroundColor DarkGray
    }
    if ($NoWaitAck) { return }

    # Drain stdout from the per-process HMDrain instance populated by the
    # add_OutputDataReceived handler (ThreadPool-driven). Wait(50) gives
    # the runspace a 50 ms heartbeat and yields back to PowerShell so
    # other cmdlets / event pumps can run; never blocks indefinitely on
    # a single .Wait. It exits on [ACK] or HasExited, and fails the
    # scenario as a hang at the hang deadline.
    $drain = $Proc.HMDrain
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        $line = $null
        if ($drain.Queue.TryDequeue([ref]$line)) {
            if (Receive-HMAppLine -Proc $Proc -Line $line) { $script:HMSendCmdAcked = $true; return }
            continue
        }
        if ($Proc.HasExited) { $script:HMSendCmdAcked = $true; return }
        if ($deadline.ElapsedMilliseconds -ge (HMScaleMs ($script:HangSeconds * 1000))) {
            throw ("HIDMaestroTest did not acknowledge '" + $Cmd + "' in " + [int]((HMScaleMs ($script:HangSeconds * 1000)) / 1000) + " s: a hang")
        }
        [void]$drain.Signal.Wait(50)
        $drain.Signal.Reset()
    }
}

# v1.3.0 -- battery is scale-aware. Read HIDMAESTRO_TIMEOUT_SCALE once at
# script load, multiply every wall-clock budget by it. Default 1.0 reproduces
# pre-1.3.0 behavior exactly. Range clamped to [0.1, 100.0]; out-of-range
# values fall back to 1.0 with a warning.
$script:HMScale = 1.0
if ($env:HIDMAESTRO_TIMEOUT_SCALE) {
    $parsed = 0.0
    if ([double]::TryParse($env:HIDMAESTRO_TIMEOUT_SCALE,
            [System.Globalization.NumberStyles]::Float,
            [System.Globalization.CultureInfo]::InvariantCulture,
            [ref]$parsed) -and $parsed -ge 0.1 -and $parsed -le 100.0) {
        $script:HMScale = $parsed
        Write-Host "Battery timeout scale: $script:HMScale (HIDMAESTRO_TIMEOUT_SCALE active)"
    } else {
        Write-Warning "HIDMAESTRO_TIMEOUT_SCALE='$env:HIDMAESTRO_TIMEOUT_SCALE' invalid or out of range [0.1, 100]; using 1.0"
    }
}

function HMScaleMs { param([int]$Ms) [int][Math]::Min([int]::MaxValue, $Ms * $script:HMScale) }

# How long a step may take before it counts as a hang: a probe's run, the
# test app's answer to a command, the test app's exit after quit. On the
# slowest machine S90 takes 14 minutes, S89 5.5, S94 4.5 and S59 3.5, and
# S71 and S73 pass their own deadlines. The deadline is an hour, so a run
# that load or another program slows still ends inside it at any timeout
# scale and only a hang reaches it.
# A hang fails its scenario and stops the process tree. Beside the
# 2026-10-19 gate a probe looped for 14 minutes, and with no deadline the
# battery would have waited for it forever.
$script:HangSeconds = 3600

# Waits for a process to exit by the hang deadline, scaled. At the
# deadline it stops the process tree and throws.
function Wait-Exit {
    param([Parameter(Mandatory)][System.Diagnostics.Process]$Proc,
          [Parameter(Mandatory)][string]$What,
          [int]$Seconds = $script:HangSeconds)
    $ms = HMScaleMs ($Seconds * 1000)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while (-not $Proc.WaitForExit([int][Math]::Max(0, [Math]::Min(1000, $ms - $sw.ElapsedMilliseconds)))) {
        # A person who closes the screen guard wants the machine now, so the
        # probe does not run to its end.
        if (Test-ScreenGuardClosed) {
            Stop-HMProcessTree -Proc $Proc
            throw ($What + ' was stopped: ' + (Get-ScreenGuardEnd))
        }
        if ($sw.ElapsedMilliseconds -ge $ms) {
            Stop-HMProcessTree -Proc $Proc
            throw ($What + ' did not finish in ' + [int]($ms / 1000) + ' s and was stopped: a hang')
        }
    }
}
function Sleep-Scaled { param([int]$Seconds) Start-Sleep -Milliseconds (HMScaleMs ($Seconds * 1000)) }

function Stop-HMTestProcess {
    param(
        [System.Diagnostics.Process]$Proc,
        # Retained for ABI compatibility with callers that still pass it;
        # ignored. The test process gets until the hang deadline to exit
        # on its own, far above any teardown it does. One still running
        # then has hung, which is a real bug: the scenario fails with it
        # and never continues past it.
        [int]$GracefulMs = 0
    )
    $null = $GracefulMs
    if (-not $Proc.HasExited) {
        # Signal quit via named EventWaitHandle. The test app spawns a
        # background quit-watcher thread that injects "quit" into its
        # internal stdin-inbox when this event fires. This bypasses every
        # stdin pipe / Console buffering issue that plagued the earlier
        # quit-via-stdin attempts on Win11 26200.
        $eventName = "Global\HMTest_Quit_$($Proc.Id)"
        try {
            $waitHandle = [System.Threading.EventWaitHandle]::OpenExisting($eventName)
            $null = $waitHandle.Set()
            $waitHandle.Dispose()
        } catch {
            # Fallback: send via stdin (works on Atom / older OS).
            try { Send-Cmd -Proc $Proc -Cmd 'quit' -NoWaitAck } catch {}
        }
        Wait-Exit -Proc $Proc -What 'HIDMaestroTest after quit'
        # An error the app reported before it exited fails the scenario.
        Read-HMAppLines $Proc
        Assert-HMNoAppError $Proc
        return 'GRACEFUL'
    }
    Read-HMAppLines $Proc
    Assert-HMNoAppError $Proc
    return 'ALREADY_EXITED'
}

# Hard-kill a test process and everything it started, as a crash or Task
# Manager's End process tree does. Windows PowerShell 5.1 runs on .NET
# Framework, whose Process.Kill takes no argument and kills one process,
# so taskkill /T does it. cmd keeps taskkill's own output and an error for
# a process already gone out of PowerShell's error stream.
function Stop-HMProcessTree {
    param([System.Diagnostics.Process]$Proc)
    if ($Proc.HasExited) { return }
    & cmd.exe /c "taskkill /PID $($Proc.Id) /T /F >nul 2>&1"
    $null = $Proc.WaitForExit(5000)
}

# Wait until the test process has created its initial controllers and the
# devnodes hold still. The test app reads stdin only once every initial
# controller exists, and it acknowledges a command after running it, so
# the acknowledgment of a resume marks the batch as created. Resume
# changes nothing while no slot is paused, and no scenario pauses one.
function Wait-Ready {
    param([System.Diagnostics.Process]$Proc)
    Send-Cmd -Proc $Proc -Cmd 'resume'
    Wait-CascadeSettle
}

# Wait for the test app's initial create to bring a controller's devnode
# PRESENT: one of HIDMaestro's own driver, or a USB/IP device on
# HIDMaestro's host controller (HMDevnodes.ps1). Returns as soon as one
# appears, or false when the app exits first or the hang deadline passes,
# and the scenario then fails with $script:NoCreateMessage. The first
# scenario of a run can take some 30 s on a heavy machine, since the
# app's HMContext init runs a full
# RemoveAllVirtualControllers, the driver install check and the phantom
# sweep, so the bound is the hang deadline and only a create that never
# brings a device reaches it.
$script:NoCreateMessage = 'the initial create brought no controller devnode: none of HIDMaestro''s driver, and no USB/IP device on HIDMaestro''s host controller'
function Wait-CreateBound {
    param(
        [string]$ProfileId,
        [System.Diagnostics.Process]$Proc
    )
    $budget = HMScaleMs ($script:HangSeconds * 1000)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $budget) {
        $present = Get-HMPresentDevnodes
        if ($present.Count -gt 0) { return $true }
        if ($Proc -and $Proc.HasExited) {
            # An app that exited says why on its [ERROR] line.
            Read-HMAppLines $Proc
            Assert-HMNoAppError $Proc
            return $false
        }
        Start-Sleep -Milliseconds 250
    }
    return $false
}

# The present HIDMaestro devnodes as one string, sorted, for comparing two
# reads.
function Get-HMPresentKey { ((Get-HMPresentDevnodes) | Sort-Object) -join '|' }

# Wait until the SDK-driven create/teardown has actually propagated to
# PnP and then settled. Two phases:
#
#   Phase A (the command has run): wait until the test process has
#     processed the command Send-Cmd sent last. The test process reads
#     stdin on one thread, only once its initial controllers exist, so a
#     command can wait behind that batch or behind earlier commands.
#     Without this phase, the stability-only check would exit early on
#     the first poll because nothing had started changing yet: the test
#     process simply had not begun processing the command. On the Atom
#     (Z8350) the queued-command latency reached 30 s and more during the
#     initial-batch phase of multi-controller scenarios. The test app
#     acknowledges a command after running it. Its creates return once
#     the device has started, on both backends. A UMDF2 teardown returns
#     once Windows has removed the devnodes, so on UMDF2 the
#     acknowledgment marks the command's change as made. A USB/IP
#     teardown returns once the host controller has unplugged the device,
#     before Windows removes its devnodes, so the phase then waits for
#     each USB device the command took from the app's slots to leave the
#     device tree, up to 120 s scaled, the leftover check's bound for a
#     removal. A change in the present set before the acknowledgment does
#     not mark the change as made: the initial batch changes the set too.
#     Send-Cmd waits for the acknowledgment unless told not to, so for
#     most commands the phase finds it already there. For a command sent
#     with -NoWaitAck the phase reads it from the process's output. Under
#     -Verbose, Send-Cmd also snapshots the present set before it writes
#     the command, and the phase prints whether the command changed it.
#
#   Phase B (stability): once a change is observed, poll until the
#     present set is stable for two consecutive 200 ms samples. The
#     SDK's UMDF2 TeardownController blocks on CM_NOTIFY_ACTION_DEVICE-
#     INSTANCEREMOVED, and Phase A waited for a USB/IP device's removal,
#     so this is usually one or two polls.
#
#   Then, while the test app runs, every slot it reports is checked
#     against the backend it runs on (Assert-HMPresentation).
#
# If Phase A reaches its budget without an acknowledgment, or the test
# process exits first, Phase B runs from there. Total worst case is the
# Phase A budget, well above any observed latency.
function Wait-CascadeSettle {
    $changeBudgetMs    = HMScaleMs 60000   # max wait for first state change
    # Phase B's wall-clock cap. Loop EXITS as soon as 2 consecutive 200 ms
    # samples agree, which on a fast box is ~600 ms -- the budget only
    # bites if state churns nonstop. On atom (Z8350, scale=2) a single
    # xbox-360-wired->BT swap can churn for ~40 s when xinputhid hits the
    # 30 s XInput-slot-wait timeout inside SetupController. Phase B must
    # outlast that or it returns mid-swap, the harness sends the next
    # command, commands queue up, Stop-HMTestProcess's graceful budget
    # bursts, Kill fires, devnodes leak. 60 s scaled covers it with
    # margin.
    $stabilityBudgetMs = HMScaleMs 60000
    $stableN           = 2

    # Pull and consume what the most recent Send-Cmd left. If null, the
    # caller didn't send a command before this settle (e.g. the final
    # post-Stop-HMTestProcess settle in Test-Scenario), so skip Phase A
    # entirely and just check stability.
    $baseline = $script:HMSendCmdBaseline
    $proc     = $script:HMSendCmdProc
    $acked    = $script:HMSendCmdAcked
    $usbBefore = $script:HMSendCmdUsbBefore
    $script:HMSendCmdBaseline = $null
    $script:HMSendCmdProc     = $null
    $script:HMSendCmdAcked    = $false
    $script:HMSendCmdUsbBefore = @()

    if ($null -ne $baseline) {
        # Phase A: wait until the test process has run the command we sent.
        # Critical on slow boxes where stdin commands can queue behind an
        # in-progress initial-batch creation. Without this, stability-only
        # would exit on the first poll because the test process simply
        # hadn't started processing yet.
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $ended = 'no acknowledgment'
        while ($sw.ElapsedMilliseconds -lt $changeBudgetMs) {
            if ($acked) { $ended = 'acknowledged'; break }
            if (-not $proc -or $proc.HasExited) { $ended = 'the test process exited'; break }
            # The acknowledgment of a command sent without waiting for it.
            $line = $null
            while ($proc.HMDrain -and $proc.HMDrain.Queue.TryDequeue([ref]$line)) {
                if (Receive-HMAppLine -Proc $proc -Line $line) { $acked = $true; break }
            }
            if (-not $acked) { Start-Sleep -Milliseconds 50 }
        }
        if ($VerbosePreference -eq 'Continue') {
            $ms = $sw.ElapsedMilliseconds
            $changed = if ((Get-HMPresentKey) -ne $baseline) { 'the devnodes changed' } else { 'the devnodes as before' }
            Write-Verbose ('    [settle] phase A: {0} after {1} ms, {2}' -f $ended, $ms, $changed)
        }
        # The USB/IP devices the command took from the app's slots leave
        # the device tree after the acknowledgment.
        if ($acked -and $proc -and $usbBefore.Count -gt 0) {
            $kept = @(Get-HMAppUsbIds $proc)
            $removed = @($usbBefore | Where-Object { $kept -notcontains $_ })
            $rsw = [System.Diagnostics.Stopwatch]::StartNew()
            $devInst = [uint32]0
            foreach ($id in $removed) {
                while ([CMxz]::CM_Locate_DevNodeW([ref]$devInst, $id, [uint32]0) -eq 0 -and $rsw.ElapsedMilliseconds -lt (HMScaleMs 120000)) {
                    Start-Sleep -Milliseconds 20
                }
                if ([CMxz]::CM_Locate_DevNodeW([ref]$devInst, $id, [uint32]0) -eq 0) {
                    # The leftover check fails the scenario if it never goes.
                    Write-Host ('    settle: {0} is still present {1} s after the command that removed it' -f $id, [int]($rsw.ElapsedMilliseconds / 1000)) -ForegroundColor Yellow
                }
            }
            if ($removed.Count -gt 0 -and $VerbosePreference -eq 'Continue') {
                Write-Verbose ('    [settle] {0} USB device(s) removed by Windows {1} ms after the acknowledgment' -f $removed.Count, $rsw.ElapsedMilliseconds)
            }
        }
    }

    # Phase B: wait for stability after change.
    $stableSw = [System.Diagnostics.Stopwatch]::StartNew()
    $prev  = ''
    $count = 0
    while ($stableSw.ElapsedMilliseconds -lt $stabilityBudgetMs) {
        $cur = Get-HMPresentKey
        if ($cur -eq $prev) {
            $count++
            if ($count -ge $stableN) { break }
        } else {
            $count = 0
            $prev  = $cur
        }
        Start-Sleep -Milliseconds 200
    }

    # An error the app reported fails the scenario, whether or not the app
    # is still running, and while it runs, what its slots present.
    if ($proc -and $proc.HMSlots) {
        Read-HMAppLines $proc
        Assert-HMNoAppError $proc
        if (-not $proc.HasExited) { Assert-HMPresentation $proc }
    }
}

# Waits until no program outside the battery's own process tree embeds
# HIDMaestro, printing who it waits for once a minute.
function Wait-NoForeignHM {
    $who = [HMForeign]::Find($PID)
    if (-not $who) { return }
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $next = 0
    while ($who) {
        if ($sw.Elapsed.TotalSeconds -ge $next) {
            Write-Host ('  waiting: {0} embeds HIDMaestro and is running ({1:N0} s)' -f $who, $sw.Elapsed.TotalSeconds) -ForegroundColor Yellow
            $next += 60
        }
        Start-Sleep -Milliseconds 1000
        $who = [HMForeign]::Find($PID)
    }
    Write-Host ('  it exited after {0:N0} s' -f $sw.Elapsed.TotalSeconds) -ForegroundColor Yellow
}

# ── The screen guard ──
#
# A controller a scenario makes is a device of the whole machine. From
# session 0, where a battery started over SSH runs, its input still goes to
# the window in front at the console, and Start, Search, Quick Settings and
# the notification center take a controller as navigation: the stick and the
# D-pad move the focus and A presses what has it. So while the battery
# runs in session 0 beside an unlocked desktop, screen_guard covers that
# desktop and holds the front, from before the first scenario to the end of
# this process, whichever way it ends. A task of the signed-in user starts
# it, since a process of session 0 cannot start one in another session, and
# the task is deleted once the guard is up.
$script:Guard = $null

# One run of screen_guard that prints and ends: its lines.
function Invoke-GuardTool {
    param([Parameter(Mandatory)][string]$Arguments)
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = Resolve-ProbeBinary 'screen_guard' 'ScreenGuard.exe'
    $psi.Arguments = $Arguments
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $p = [System.Diagnostics.Process]::Start($psi)
    $err = $p.StandardError.ReadToEndAsync()
    $text = $p.StandardOutput.ReadToEnd()
    $p.WaitForExit()
    if ($p.ExitCode -ne 0) { throw ('ScreenGuard ' + $Arguments + ' exit ' + $p.ExitCode + ': ' + $err.Result.Trim()) }
    return @($text -split "`r?`n" | Where-Object { $_ })
}

# The guard's answer to "state", "take" or "end" (Pipe.cs), or an exception
# when it does not answer.
function Read-ScreenGuard {
    param([string]$Ask = 'state')
    $c = New-Object System.IO.Pipes.NamedPipeClientStream('.', $script:Guard.Pipe, [System.IO.Pipes.PipeDirection]::InOut)
    try {
        $c.Connect(2000)
        $w = New-Object System.IO.StreamWriter($c)
        $w.AutoFlush = $true
        $w.WriteLine($Ask)
        return ((New-Object System.IO.StreamReader($c)).ReadLine() | ConvertFrom-Json)
    } finally { $c.Dispose() }
}

function Test-ScreenGuardClosed { return [bool]($script:Guard -and ($script:Guard.Failed -or ($script:Guard.Process -and $script:Guard.Process.HasExited))) }

# Why the guard is not up, from its own log.
function Get-ScreenGuardEnd {
    if ($script:Guard.Failed) { return $script:Guard.Failed }
    $why = @(Get-Content -LiteralPath $script:Guard.Log -ErrorAction SilentlyContinue | Where-Object { $_ -match ' (a person closed it|could not start|its time limit)' } | Select-Object -Last 1)
    if ($why.Count) { return ('the screen guard is closed (' + $why[0] + ')') }
    return ('the screen guard ended by itself, log ' + $script:Guard.Log)
}

# Starts the guard when it is wanted and not up yet: a desktop that was
# locked when the battery began can be unlocked later.
function Start-ScreenGuard {
    if ($script:Guard -or $NoScreenGuard -or -not $script:MachineFacts.Session0) { return }
    $console = @(Invoke-GuardTool 'console') -join ''
    if ($console -notmatch '^unlocked (\d+) (.+)$') { return }
    $user = $Matches[2]
    $exe = Resolve-ProbeBinary 'screen_guard' 'ScreenGuard.exe'
    $log = Join-Path $env:TEMP 'HIDMaestro_screen_guard.log'
    Remove-Item -LiteralPath $log -Force -ErrorAction SilentlyContinue
    $script:Guard = @{ Pipe = "HIDMaestroScreenGuard$PID"; Log = $log; Process = $null; Failed = $null }
    $name = "HIDMaestro screen guard $PID"
    $task = @{
        TaskName  = $name
        Action    = New-ScheduledTaskAction -Execute $exe -Argument ('guard --battery {0} --pipe {1} --log "{2}"' -f $PID, $script:Guard.Pipe, $log)
        Principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
        Settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero)
    }
    try {
        $null = Register-ScheduledTask @task -Force
        Start-ScheduledTask -TaskName $name
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $state = $null
        while (-not ($state -and $state.ready)) {
            if ($sw.ElapsedMilliseconds -ge (HMScaleMs 30000)) {
                throw ('the screen guard did not get in front of the desktop of ' + $user + ' in 30 s: ' + $(if ($state) { $state.program + ' is' } else { 'it does not answer' }) + ', log ' + $log)
            }
            Start-Sleep -Milliseconds 100
            try { $state = Read-ScreenGuard } catch { $state = $null }
        }
        $script:Guard.Process = Get-Process -Id $state.pid
        $null = $script:Guard.Process.Handle
    } catch {
        $script:Guard.Failed = 'no screen guard: ' + $_.Exception.Message
        throw $script:Guard.Failed
    } finally { Unregister-ScheduledTask -TaskName $name -Confirm:$false -ErrorAction SilentlyContinue }
    Write-Host ('Screen guard: up over the desktop of ' + $user + ', log ' + $log)
}

# Throws unless the guard is up and in front, and when another window came to
# the front since the last call: what a scenario sent could have reached it.
function Assert-ScreenGuard {
    if (-not $script:Guard) { return }
    $seen = @()
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        if (Test-ScreenGuardClosed) { throw (Get-ScreenGuardEnd) }
        $state = $null
        try { $state = Read-ScreenGuard 'take' } catch { }
        if ($state) {
            $seen += @($state.changes)
            if ($state.front -or $state.locked) { break }
        }
        if ($sw.ElapsedMilliseconds -ge (HMScaleMs 10000)) {
            throw ('the screen guard is not in front of the desktop: ' + $(if ($state) { $state.program + ' is' } else { 'it does not answer' }) + ', log ' + $script:Guard.Log)
        }
        Start-Sleep -Milliseconds 100
    }
    if ($seen.Count -gt 0) { throw ('another window came to the front of the desktop: ' + ($seen -join '; ')) }
}

function Stop-ScreenGuard {
    if (-not $script:Guard) { return }
    if (-not (Test-ScreenGuardClosed)) {
        try { $null = Read-ScreenGuard 'end' } catch { }
        if ($script:Guard.Process) { $null = $script:Guard.Process.WaitForExit((HMScaleMs 10000)) }
    }
}

# What a press in Quick Settings turns on and off, read before the first
# scenario and after the last: each radio, and the accessibility settings of
# the user at the console. The battery may change none of it.
function Read-Switches {
    $all = [ordered]@{}
    try {
        foreach ($line in (Invoke-GuardTool 'switches')) {
            $pair = $line -split ': ', 2
            $all[$pair[0]] = $pair[1]
        }
    } catch { $all['switches'] = 'not read, ' + $_.Exception.Message }
    return $all
}

# Run a scenario function and capture PASS/FAIL with leftover diagnosis.
function Test-Scenario {
    param(
        [string]$Name,
        [scriptblock]$Body
    )
    if ($Name -notlike $Filter) { return $null }

    Write-Host ''
    Write-Host ('=== ' + $Name + ' ===') -ForegroundColor Cyan
    # The scenario a probe's skip lines are judged against (Assert-ProbeSkips).
    $script:CurrentScenario = $Name
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    [HMForeign]::Watch($PID)

    # Snapshot baseline BEFORE scenario runs.
    $baseline = Get-HMPresentDevnodes

    $err = $null
    try {
        Start-ScreenGuard
        Assert-ScreenGuard
        & $Body
    } catch {
        $err = $_
    }

    # A process the scenario started that embeds HIDMaestro and outlived
    # what started it is a leak. It fails the scenario, and the battery
    # stops it so the next scenario starts clean.
    $orphans = @([HMForeign]::Orphans($PID))
    # A child the scenario ended can still be exiting here. Wait for it
    # to go: only one still running at the hang bound is a leak.
    if ($orphans.Count -gt 0) {
        $orphanSw = [System.Diagnostics.Stopwatch]::StartNew()
        while ($orphans.Count -gt 0 -and $orphanSw.ElapsedMilliseconds -lt (HMScaleMs 60000)) {
            Start-Sleep -Milliseconds 250
            $orphans = @([HMForeign]::Orphans($PID))
        }
    }
    if ($orphans.Count -gt 0) {
        $names = @(foreach ($o in $orphans) {
            $p = Get-Process -Id $o -ErrorAction SilentlyContinue
            if ($p) { $p.ProcessName + ' (' + $o + ')' }
            & cmd.exe /c "taskkill /PID $o /T /F >nul 2>&1"
        })
        if (-not $err) { $err = 'the scenario left running: ' + ($names -join ', ') }
    }

    # Scenario should have exited the test process by now; settle window
    # for any in-flight resurrection attempts. The settle checks the error
    # the app reported for the last command, which can be the scenario's
    # failure, so it is the scenario's to report, never the run's.
    try { Wait-CascadeSettle }
    catch { if (-not $err) { $err = $_ } }
    $script:HMSendCmdProc = $null
    $script:HMSendCmdBaseline = $null
    $script:HMSendCmdUsbBefore = @()
    $after = Get-HMPresentDevnodes

    # Anything PRESENT after that was not PRESENT before is a leftover
    # (the scenario created it and did not clean it up).
    # Get-HMLeftovers already returns one array. Wrapping its output in
    # @() would make that array the single element of another, so an
    # empty result would count as one leftover.
    $leftovers = Get-HMLeftovers -Baseline $baseline -After $after
    # Windows removes devices from a backlog, so a devnode still present
    # here may be on its way out. Wait for each one to go. Only a devnode
    # still present at the hang bound is a leftover.
    if ($leftovers.Count -gt 0) {
        $leftSw = [System.Diagnostics.Stopwatch]::StartNew()
        while ($leftovers.Count -gt 0 -and $leftSw.ElapsedMilliseconds -lt (HMScaleMs 120000)) {
            Start-Sleep -Milliseconds 250
            $after = Get-HMPresentDevnodes
            $leftovers = Get-HMLeftovers -Baseline $baseline -After $after
        }
    }

    # What came to the front while the scenario ran is its failure, its
    # devices' removal included.
    try { Assert-ScreenGuard }
    catch { if (-not $err) { $err = $_ } elseif ("$err" -ne "$_") { Write-Host ('    ' + $_) -ForegroundColor Red } }

    $sw.Stop()
    $beside = [HMForeign]::Stop()
    if ($beside) {
        Write-Host ('  [RERUN] ' + $beside + ' embeds HIDMaestro and ran beside it, so this run does not count') -ForegroundColor Yellow
        return [PSCustomObject]@{ Name = $Name; Rerun = $true }
    }
    $result = [PSCustomObject]@{
        Name        = $Name
        Rerun       = $false
        Pass        = ($null -eq $err) -and ($leftovers.Count -eq 0)
        DurationMs  = $sw.ElapsedMilliseconds
        Error       = $err
        Leftovers   = $leftovers
        BaselineCount = $baseline.Count
        AfterCount    = $after.Count
    }

    if ($result.Pass) {
        Write-Host ('  [PASS] ' + $result.DurationMs + 'ms') -ForegroundColor Green
    } else {
        Write-Host ('  [FAIL] ' + $result.DurationMs + 'ms') -ForegroundColor Red
        if ($err) { Write-Host ('    Exception: ' + $err) -ForegroundColor Red }
        foreach ($l in $leftovers) {
            Write-Host ('    Leftover (PRESENT, should be GONE): ' + $l) -ForegroundColor Red
        }
    }
    return $result
}

# ====================================================================
#  Scenarios
# ====================================================================

# S1: Basic single-controller swap cycle (the regression v1.1.31 fixed).
# ────────────────────────────────────────────────────────────────────
#  Invoke-Probe
# ────────────────────────────────────────────────────────────────────

# Run a probe with its stdout captured, and on failure print the tail so
# the log says WHICH assertion went red rather than only an exit code.
# S53 failed once in a full run and passed every isolated reproduction;
# with no captured output there was nothing to diagnose it from, which is
# how a one-off becomes a guess. The transcript is kept next to the probe
# so a passing run leaves the evidence too.
function Invoke-Probe {
    param(
        [Parameter(Mandatory)][string]$Dir,
        [Parameter(Mandatory)][string]$Exe,
        [Parameter(Mandatory)][string]$Message,
        [int[]]$SkipCodes = @(),
        # Passed to the probe as its command line. Two scenarios that run
        # one probe with different arguments also pass a distinct -Tag, so
        # each keeps its own transcript.
        [string]$Arguments = '',
        [string]$Tag = '',
        [int]$DeadlineSeconds = $script:HangSeconds
    )
    $probe = Resolve-ProbeBinary $Dir $Exe
    $name = [IO.Path]::GetFileNameWithoutExtension($Exe)
    if ($Tag) { $name += '_' + $Tag }
    $out = Join-Path $env:TEMP ("HIDMaestro_probe_" + $name + ".log")
    $err = "$out.err"
    $start = @{
        FilePath               = $probe
        PassThru               = $true
        NoNewWindow            = $true
        RedirectStandardOutput = $out
        RedirectStandardError  = $err
    }
    # Start-Process rejects an empty -ArgumentList, so it is passed only
    # when there is something to pass.
    if ($Arguments) { $start.ArgumentList = $Arguments }
    $p = Start-Process @start
    # The exit code reads back only through a handle taken while the
    # process runs.
    $null = $p.Handle
    Wait-ProbeExit -Proc $p -Out $out -Exe $Exe -Seconds $DeadlineSeconds
    Resolve-ProbeExit -ExitCode $p.ExitCode -Out $out -Exe $Exe -Message $Message -SkipCodes $SkipCodes
}

# Wait-Exit for a probe with a transcript: a hang prints the transcript's
# tail, as a failure does, before the scenario fails.
function Wait-ProbeExit {
    param([Parameter(Mandatory)][System.Diagnostics.Process]$Proc, [Parameter(Mandatory)][string]$Out,
          [Parameter(Mandatory)][string]$Exe, [int]$Seconds = $script:HangSeconds)
    try { Wait-Exit -Proc $Proc -What $Exe -Seconds $Seconds }
    catch {
        $hang = $_.Exception.Message
        try { Resolve-ProbeExit -ExitCode -1 -Out $Out -Exe $Exe -Message $hang } catch {}
        throw $hang
    }
}

# The skips a scenario takes by design: parts written for another backend,
# architecture or driver policy, or for a state the battery must not change,
# each named by the condition its probe prints. Pattern is matched from the
# start of the line's text, after its [SKIP], [LIMIT] or SKIP: marker. Any
# other skip fails its scenario, since a part that did not run measured
# nothing (README.md, "Expected skips").
$script:ByDesignSkips = @(
    @{ Scenario = 'S67_Wgi_Mapping'; Pattern = "the listing checks: GameInput's key for 054C:0CE6 holds HapticFeedback = DS5,"
       Why = "GameInput's own key, which the battery never edits" }
    @{ Scenario = 'S68_Vr_Driver_Conflict'; Pattern = 'an unregister with no HKLM\\SOFTWARE\\HIDMaestro: the key is there$'
       Why = "it runs where HIDMaestro's driver never made the key, as on ARM64" }
    @{ Scenario = 'S71_Coexistence'; Pattern = "[A-Z][0-9a-z]?: .*this machine's backend is USB/IP, where this SDK installs no HIDMaestro driver package$"
       Why = 'a part of the UMDF2 backend' }
    @{ Scenario = 'S71_Coexistence'; Pattern = '(U: the v1\.12\.0 race|W8): the create runs on USB/IP, which maps its input section without passing the UMDF2 create'
       Why = 'a part of the UMDF2 backend' }
    @{ Scenario = 'S71_Coexistence'; Pattern = "(J|W5, W6|W11, W12, W13): the v1\.12\.0 and v1\.11\.0 programs run only on HIDMaestro's UMDF2 driver, which Windows on this machine does not install$"
       Why = "a part of HIDMaestro's UMDF2 driver, which Windows on ARM64 refuses" }
    @{ Scenario = 'S71_Coexistence'; Pattern = "Z2: the deploy gate is the one every UMDF2 create passes, and this machine's creates run on USB/IP$"
       Why = 'a part of the UMDF2 backend' }
    @{ Scenario = 'S71_Coexistence'; Pattern = "Z[9ef]: the part tests HIDMaestro's WinUSB package against input\.inf, and Windows on this machine refuses the package,"
       Why = "a part of HIDMaestro's WinUSB package, which Windows on ARM64 refuses" }
    @{ Scenario = 'S72_Protected_Staging'; Pattern = "I: a deploy stages HIDMaestro's driver payload and hmswd\.exe, and this machine's backend is USB/IP,"
       Why = 'a part of the UMDF2 backend' }
    @{ Scenario = 'S77_Pnp_Notify'; Pattern = "[a-z0-9-]+: (the SDK's removal test: on USB/IP the Dispose unplugs the device|a child's REMOVED before RemoveDevice let the PnP lock go: on USB/IP no RemoveDevice runs|the order in which a closed program's pad goes: on USB/IP Windows removes a pad's devices with their USB device$|how often its Dispose removes a software device: on USB/IP a pad has none$)"
       Why = 'a part of the UMDF2 backend' }
    @{ Scenario = 'S87_Interop_Decl'; Pattern = 'DifRemoveDevice and the record a UMDF2 dispose leaves: the controller ran on USB/IP$'
       Why = 'a part of the UMDF2 backend' }
    @{ Scenario = 'S94_Program_Equivalence'; Pattern = 'inline, JIT on ARM64:'
       Why = 'what the JIT shows on ARM64. The NativeAOT part reads every path' }
    @{ Scenario = 'S101_Uninstall'; Pattern = 'Windows Sandbox is available here, so the real removal runs only inside it\.$'
       Why = 'the fixture part stands in for Windows Sandbox where there is none' }
    @{ Scenario = 'S104_Driver_Signing'; Pattern = "Windows installs HIDMaestro's driver on this machine\.$"
       Why = "the part for a machine whose Windows refuses HIDMaestro's driver package" }
    @{ Scenario = 'S104_Driver_Signing'; Pattern = 'The driver store holds no HIDMaestro catalog\.$'
       Why = "the part for a machine whose Windows installs HIDMaestro's driver package" }
    # Parts that do not qualify on a machine without what they need. When
    # names the fact (Get-MachineFacts), read before the first scenario, so
    # the line passes only on a machine that lacks it.
    @{ Scenario = 'S73_Usbip_Clean_Install'; Pattern = 'Windows Sandbox \(wsb\.exe\) is not available on this machine\.$'; When = 'NoSandbox'
       Why = 'Windows Sandbox is not on this machine' }
    @{ Scenario = 'S101_Uninstall'; Pattern = 'Windows Sandbox \(wsb\.exe\) is not available on this machine\.$'; When = 'NoSandbox'
       Why = 'Windows Sandbox is not on this machine, so the fixture part runs the removal' }
    @{ Scenario = 'S54_Valve_Steam'; Pattern = 'no Steam client installed on this machine\.$'; When = 'NoSteam'
       Why = 'the Steam client is not on this machine' }
    @{ Scenario = 'S65_Switch2_Composite'; Pattern = 'no Steam client installed on this machine\.$'; When = 'NoSteam'
       Why = 'the Steam client is not on this machine' }
    @{ Scenario = 'S62_Valve_Firmware'; Pattern = 'no Steam hardware updater on this machine\.$'; When = 'NoSteamUpdater'
       Why = "Steam's hardware updater is not on this machine" }
    @{ Scenario = 'S50_Vr_Controller_Smoke'; Pattern = 'SteamVR not installed on this machine; live phase requires it\.$'; When = 'NoSteamVR'
       Why = 'SteamVR is not on this machine' }
    @{ Scenario = 'S72_Protected_Staging'; Pattern = '(I11: SteamVR is not installed, so nothing registers the OpenVR driver$|OF7: no OpenVR folders on this machine \()'; When = 'NoSteamVR'
       Why = 'SteamVR is not on this machine, and HIDMaestro makes its OpenVR folders only where it is' }
    @{ Scenario = 'S37_Layout_Audit_Check'; Pattern = 'microsoft-designer-keyboard: .*not run here: this program runs in session 0,'; When = 'Session0'
       Why = 'Raw Input lists no device in session 0' }
    @{ Scenario = 'S50_Vr_Controller_Smoke'; Pattern = 'legacy reader app: not run here: this program runs in session 0,'; When = 'Session0'
       Why = "session 0 has no display for SteamVR's compositor" }
    @{ Scenario = 'S67_Wgi_Mapping'; Pattern = "WGI's readings of the XUSB pad: WGI gave this process no reading of the pad xusb22 drives"; When = 'Session0'
       Why = "WGI gives a session 0 process no reading of a pad Windows' xusb22 drives" }
    @{ Scenario = 'S70_Kbm_Raw_Input'; Pattern = 'not run here: this program runs in session 0,'; When = 'Session0'
       Why = 'Raw Input lists no device in session 0' }
    @{ Scenario = 'S71_Coexistence'; Pattern = '[CY]: .*not run here: this program runs in session 0,'; When = 'Session0'
       Why = 'session 0 has no Raw Input device and no signed-in user' }
    @{ Scenario = 'S61_Driver_Catalog'; Pattern = '(X64|Arm64)( WinUSB)? signing: no signing certificate on this machine'; When = 'Arm64'
       Why = "Windows on ARM64 refuses HIDMaestro's driver package, with which its signing certificate is made" }
)
# The by-design skips this run took, for the summary.
$script:ByDesignTaken = New-Object System.Collections.Generic.List[string]
$script:CurrentScenario = ''

# Each line of a probe's transcript that starts with [SKIP], [LIMIT] or
# SKIP:, the probe's own words for a part it did not run, or ran with less
# than another machine gives it. A [NOTE] that quotes one, as S73 quotes
# the probes it runs inside Windows Sandbox, is not one.
function Get-ProbeSkips {
    param([string]$Out)
    if (-not $Out -or -not (Test-Path $Out)) { return @() }
    @(foreach ($l in @(Get-Content $Out -ErrorAction SilentlyContinue)) {
        if ($l -match '^\s*(\[SKIP\]|\[LIMIT\]|SKIP:)\s*(.*)$') {
            [PSCustomObject]@{ Line = $l.Trim(); Text = $Matches[2].Trim() }
        }
    })
}

# Prints each skip line a probe wrote, and fails the scenario on any that
# the by-design list does not name for it. A skip exit with no skip line
# fails it too, since nothing says what did not run.
function Assert-ProbeSkips {
    param([string]$Out, [string]$Exe, [bool]$SkipExit, [int]$ExitCode)
    $unexpected = New-Object System.Collections.Generic.List[string]
    $skips = @(Get-ProbeSkips $Out)
    foreach ($s in $skips) {
        $entry = $script:ByDesignSkips | Where-Object {
            $script:CurrentScenario -like $_.Scenario -and $s.Text -match ('^' + $_.Pattern) -and
                (-not $_.When -or ($script:MachineFacts -and $script:MachineFacts[$_.When]))
        } | Select-Object -First 1
        if ($entry) {
            Write-Host ('      ' + $s.Line) -ForegroundColor DarkYellow
            Write-Host ('        ' + $(if ($entry.When) { 'not qualifying here: ' } else { 'by design: ' }) + $entry.Why) -ForegroundColor DarkYellow
            $script:ByDesignTaken.Add($script:CurrentScenario + ': ' + $s.Line)
        } else {
            Write-Host ('      ' + $s.Line) -ForegroundColor Red
            $unexpected.Add($s.Line)
        }
    }
    if ($SkipExit -and $skips.Count -eq 0) { $unexpected.Add('exit ' + $ExitCode + ' with no skip line') }
    if ($unexpected.Count -gt 0) {
        Write-Host ('    full transcript: ' + $Out) -ForegroundColor Yellow
        throw ($Exe + ' did not run what this machine must run: ' + ($unexpected -join ' | '))
    }
}

# What Invoke-Probe does once the probe has exited: a skip code prints
# [SKIP] and judges the probe's own skip lines, an exit of 0 judges the
# skip lines of the parts the probe skipped, and any other exit prints the
# probe's [FAIL] lines, or its tail, and throws. A skip the by-design list
# does not name throws as a failure does.
function Resolve-ProbeExit {
    param([int]$ExitCode, [string]$Out, [string]$Exe, [string]$Message, [int[]]$SkipCodes = @())
    if ($SkipCodes -contains $ExitCode) {
        Write-Host ('    [SKIP] probe reported exit ' + $ExitCode) -ForegroundColor Yellow
        Assert-ProbeSkips -Out $Out -Exe $Exe -SkipExit $true -ExitCode $ExitCode
        return
    }
    if ($ExitCode -eq 0) { Assert-ProbeSkips -Out $Out -Exe $Exe -SkipExit $false -ExitCode 0 }
    if ($ExitCode -ne 0) {
        if (Test-Path $Out) {
            $lines = @(Get-Content $Out -ErrorAction SilentlyContinue)
            $failed = @($lines | Where-Object { $_ -match '\[FAIL\]' })
            if ($failed.Count -gt 0) {
                Write-Host '    probe failures:' -ForegroundColor Red
                foreach ($l in $failed) { Write-Host ('      ' + $l.Trim()) -ForegroundColor Red }
            } else {
                Write-Host '    probe tail:' -ForegroundColor Red
                foreach ($l in ($lines | Select-Object -Last 15)) { Write-Host ('      ' + $l.Trim()) -ForegroundColor Red }
            }
            Write-Host ('    full transcript: ' + $Out) -ForegroundColor Yellow
        }
        throw ($Exe + ' exited ' + $ExitCode + ' - ' + $Message)
    }
}

# Starts a probe whose work runs on a machine of its own, so it can run
# beside the scenarios ahead of its slot: S73's Windows Sandbox. The slot
# waits for it with Complete-BackgroundProbe and judges it as Invoke-Probe
# would. A probe that cannot start fails at its slot, not here.
function Start-BackgroundProbe {
    param([Parameter(Mandatory)][string]$Dir, [Parameter(Mandatory)][string]$Exe,
          [string]$Arguments = '', [string]$Tag = '')
    try {
        $probe = Resolve-ProbeBinary $Dir $Exe
        $name = [IO.Path]::GetFileNameWithoutExtension($Exe)
        if ($Tag) { $name += '_' + $Tag }
        $out = Join-Path $env:TEMP ('HIDMaestro_probe_' + $name + '.log')
        $start = @{
            FilePath               = $probe
            PassThru               = $true
            NoNewWindow            = $true
            RedirectStandardOutput = $out
            RedirectStandardError  = "$out.err"
        }
        if ($Arguments) { $start.ArgumentList = $Arguments }
        $p = Start-Process @start
        # The exit code reads back only through a handle taken while the
        # process runs.
        $null = $p.Handle
        return @{ Process = $p; Out = $out; Exe = $Exe; Error = $null }
    } catch {
        return @{ Error = $_ }
    }
}

function Complete-BackgroundProbe {
    param([Parameter(Mandatory)][hashtable]$Run, [Parameter(Mandatory)][string]$Message, [int[]]$SkipCodes = @(),
          [int]$DeadlineSeconds = $script:HangSeconds)
    if ($Run.Error) { throw $Run.Error }
    # The deadline counts from the probe's start, not from this slot.
    $left = [Math]::Max(1, $DeadlineSeconds - [int]((Get-Date) - $Run.Process.StartTime).TotalSeconds)
    Wait-ProbeExit -Proc $Run.Process -Out $Run.Out -Exe $Run.Exe -Seconds $left
    Write-Host ('    ran beside the scenarios ahead of it, {0:N1} s' -f ($Run.Process.ExitTime - $Run.Process.StartTime).TotalSeconds)
    Resolve-ProbeExit -ExitCode $Run.Process.ExitCode -Out $Run.Out -Exe $Run.Exe -Message $Message -SkipCodes $SkipCodes
}

function Scenario-Single-360-BT-360 {
    $proc = Start-HMTestProcess -ProfileIds @($Profiles.Xbox360)
    try {
        if (-not (Wait-CreateBound -ProfileId $Profiles.Xbox360 -Proc $proc)) { throw $script:NoCreateMessage }
        Wait-Ready -Proc $proc

        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.XboxBT)
        Wait-CascadeSettle

        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.Xbox360)
        Wait-CascadeSettle
    } finally {
        Stop-HMTestProcess -Proc $proc | Out-Null
    }
}

# S2: User's secondary regression: double cycle. After fix, no leftovers
# even with two full back-and-forth swaps.
function Scenario-Single-360-BT-360-BT {
    $proc = Start-HMTestProcess -ProfileIds @($Profiles.Xbox360)
    try {
        if (-not (Wait-CreateBound -ProfileId $Profiles.Xbox360 -Proc $proc)) { throw $script:NoCreateMessage }
        Wait-Ready -Proc $proc

        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.XboxBT);    Wait-CascadeSettle
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.Xbox360);   Wait-CascadeSettle
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.XboxBT);    Wait-CascadeSettle
    } finally {
        Stop-HMTestProcess -Proc $proc | Out-Null
    }
}

# S3: Long cycle, 8 swaps. Stress-tests the per-call unique suffix
# scheme (v1.1.30) and the SwDevice teardown path repeatedly. Each swap
# starts on a settled device tree: after the app's acknowledgment the
# present devnodes read the same three times 50 ms apart (scaled), where
# Wait-CascadeSettle reads them 200 ms apart. Polled every 10 ms for 1.5 s
# after each of 40 acknowledgments on the bench (the resume and four
# runs of the eight swaps), the set never changed once the app had
# acknowledged, since the SDK's swap returns after Windows has removed
# the old device and created the new one.
function Scenario-Single-LongCycle {
    $sequence = @(
        $Profiles.XboxBT, $Profiles.Xbox360,
        $Profiles.XboxBT, $Profiles.Xbox360,
        $Profiles.XboxBT, $Profiles.Xbox360,
        $Profiles.XboxBT, $Profiles.Xbox360
    )
    function Wait-Settled {
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $prev = $null
        $count = 0
        while ($sw.ElapsedMilliseconds -lt (HMScaleMs 60000)) {
            $cur = ((Get-HMPresentDevnodes) | Sort-Object) -join '|'
            if ($cur -eq $prev) {
                $count++
                if ($count -ge 2) {
                    # What each slot presents, as every other settle checks.
                    if ($script:HMSendCmdProc) { Read-HMAppLines $script:HMSendCmdProc; Assert-HMPresentation $script:HMSendCmdProc }
                    return
                }
            } else {
                $count = 0
                $prev = $cur
            }
            Start-Sleep -Milliseconds (HMScaleMs 50)
        }
    }
    $proc = Start-HMTestProcess -ProfileIds @($Profiles.Xbox360)
    try {
        if (-not (Wait-CreateBound -ProfileId $Profiles.Xbox360 -Proc $proc)) { throw $script:NoCreateMessage }
        Send-Cmd -Proc $proc -Cmd 'resume'
        Wait-Settled
        foreach ($p in $sequence) {
            Send-Cmd -Proc $proc -Cmd ('0 ' + $p)
            Wait-Settled
        }
    } finally {
        Stop-HMTestProcess -Proc $proc | Out-Null
    }
}

# S4: Cycle starting with BT (xinputhid path first).
function Scenario-Single-BT-360-BT {
    $proc = Start-HMTestProcess -ProfileIds @($Profiles.XboxBT)
    try {
        if (-not (Wait-CreateBound -ProfileId $Profiles.XboxBT -Proc $proc)) { throw $script:NoCreateMessage }
        Wait-Ready -Proc $proc

        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.Xbox360);   Wait-CascadeSettle
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.XboxBT);    Wait-CascadeSettle
    } finally {
        Stop-HMTestProcess -Proc $proc | Out-Null
    }
}

# S5: Mixed family swap. Non-Xbox profiles take a different code path
# (plain HID, no companions). Verifies cross-family transitions.
function Scenario-Single-Mixed-Families {
    $proc = Start-HMTestProcess -ProfileIds @($Profiles.Xbox360)
    try {
        if (-not (Wait-CreateBound -ProfileId $Profiles.Xbox360 -Proc $proc)) { throw $script:NoCreateMessage }
        Wait-Ready -Proc $proc

        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.DualSense);   Wait-CascadeSettle
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.SwitchPro);   Wait-CascadeSettle
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.XboxBT);      Wait-CascadeSettle
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.Xbox360);     Wait-CascadeSettle
    } finally {
        Stop-HMTestProcess -Proc $proc | Out-Null
    }
}

# S6: Same-profile re-create. Swap a controller TO ITSELF should still
# tear down the old, create a new with same identity. Tests that the
# per-call unique suffix gives a fresh devnode vs. accidentally reusing.
function Scenario-Single-SameProfileSwap {
    $proc = Start-HMTestProcess -ProfileIds @($Profiles.XboxBT)
    try {
        if (-not (Wait-CreateBound -ProfileId $Profiles.XboxBT -Proc $proc)) { throw $script:NoCreateMessage }
        Wait-Ready -Proc $proc

        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.XboxBT);   Wait-CascadeSettle
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.XboxBT);   Wait-CascadeSettle
    } finally {
        Stop-HMTestProcess -Proc $proc | Out-Null
    }
}

# S7: Multi-controller create + idle + clean exit. Baseline for
# multi-slot teardown: every slot's devnodes must drain on quit.
function Scenario-Multi-CreateAll-Idle {
    $proc = Start-HMTestProcess -ProfileIds @(
        $Profiles.Xbox360, $Profiles.XboxBT,
        $Profiles.DualSense, $Profiles.SwitchPro
    )
    try {
        Wait-Ready -Proc $proc
    } finally {
        Stop-HMTestProcess -Proc $proc | Out-Null
    }
}

# S8: Multi-controller, swap one slot's profile while others stay live.
# Catches cross-slot state leakage during a single-slot swap.
function Scenario-Multi-SwapOneSlot {
    $proc = Start-HMTestProcess -ProfileIds @(
        $Profiles.Xbox360, $Profiles.Xbox360,
        $Profiles.Xbox360, $Profiles.Xbox360
    )
    try {
        Wait-Ready -Proc $proc
        # Swap slot 1 through a full cycle; slots 0,2,3 should be untouched.
        Send-Cmd -Proc $proc -Cmd ('1 ' + $Profiles.XboxBT);    Wait-CascadeSettle
        Send-Cmd -Proc $proc -Cmd ('1 ' + $Profiles.Xbox360);   Wait-CascadeSettle
        Send-Cmd -Proc $proc -Cmd ('1 ' + $Profiles.XboxBT);    Wait-CascadeSettle
    } finally {
        Stop-HMTestProcess -Proc $proc | Out-Null
    }
}

# S9: Multi-controller, swap each slot to a different profile. The
# "real PadForge" usage where every slot can be reconfigured live.
function Scenario-Multi-SwapAllSlots {
    $proc = Start-HMTestProcess -ProfileIds @(
        $Profiles.Xbox360, $Profiles.Xbox360,
        $Profiles.Xbox360, $Profiles.Xbox360
    )
    try {
        Wait-Ready -Proc $proc
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.XboxBT);       Wait-CascadeSettle
        Send-Cmd -Proc $proc -Cmd ('1 ' + $Profiles.DualSense);    Wait-CascadeSettle
        Send-Cmd -Proc $proc -Cmd ('2 ' + $Profiles.SwitchPro);    Wait-CascadeSettle
        Send-Cmd -Proc $proc -Cmd ('3 ' + $Profiles.XboxOneBT);    Wait-CascadeSettle
    } finally {
        Stop-HMTestProcess -Proc $proc | Out-Null
    }
}

# S10: Multi-controller + remove (without replacement). Tests that
# 'remove <idx>' tears down a slot fully without disturbing siblings.
function Scenario-Multi-RemoveOne {
    $proc = Start-HMTestProcess -ProfileIds @(
        $Profiles.Xbox360, $Profiles.XboxBT,
        $Profiles.DualSense
    )
    try {
        Wait-Ready -Proc $proc
        Send-Cmd -Proc $proc -Cmd 'remove 1';   Wait-CascadeSettle
    } finally {
        Stop-HMTestProcess -Proc $proc | Out-Null
    }
}

# S11: Multi-controller, multiple xinputhid-INF profiles concurrently.
# xinputhid binds via INF match on hardware ID. Three different
# xinputhid profiles in three slots verifies the kernel filter does
# not cross-bind or clip any of them on teardown.
function Scenario-Multi-MultipleXinputhid {
    $proc = Start-HMTestProcess -ProfileIds @(
        $Profiles.XboxBT, $Profiles.XboxOneBT, $Profiles.XboxEliteBT
    )
    try {
        Wait-Ready -Proc $proc
        # Swap slot 1 to non-xinputhid family, then back.
        Send-Cmd -Proc $proc -Cmd ('1 ' + $Profiles.Xbox360);   Wait-CascadeSettle
        Send-Cmd -Proc $proc -Cmd ('1 ' + $Profiles.XboxOneBT); Wait-CascadeSettle
    } finally {
        Stop-HMTestProcess -Proc $proc | Out-Null
    }
}

# S12: Process force-kill recovery. Spawn, create, KILL (no graceful
# quit), then a fresh process spawn (cleanup) must purge the orphans.
# Regression catch for: force-kill leaving phantoms that the next
# session's RemoveAllVirtualControllers can not drain.
function Scenario-ForceKill-Recovery {
    $proc1 = Start-HMTestProcess -ProfileIds @($Profiles.Xbox360, $Profiles.XboxBT)
    Wait-Ready -Proc $proc1
    # Hard-kill: no quit, no clean dispose. Simulates user closing
    # PadForge from Task Manager / a crash.
    Stop-HMProcessTree -Proc $proc1
    $proc1.WaitForExit(5000) | Out-Null
    Wait-CascadeSettle

    # Now run a clean session that should clean up the orphans on
    # startup and leave a clean post-state on quit.
    $proc2 = Start-HMTestProcess -ProfileIds @($Profiles.DualSense)
    try {
        Wait-Ready -Proc $proc2
    } finally {
        Stop-HMTestProcess -Proc $proc2 | Out-Null
    }
}

# S13: Across-process recreation. Mirrors every PadForge launch after a
# prior session: same controllerIndex, same profile, fresh process. The
# kernel's reuse-existing fast path on identical (enumerator+suffix+
# ContainerID) tuples is the trap; v1.1.20's per-process PID prefix
# fixes it. This regression-catches if that prefix ever stops varying.
function Scenario-AcrossProcess-Recreation {
    $proc1 = Start-HMTestProcess -ProfileIds @($Profiles.XboxBT, $Profiles.Xbox360)
    Wait-Ready -Proc $proc1
    Stop-HMTestProcess -Proc $proc1 | Out-Null
    Wait-CascadeSettle  # wait for the prior proc's teardowns to fully drain

    # Same profiles, fresh process. Should NOT hit empty-shell state on
    # subsequent runs.
    $proc2 = Start-HMTestProcess -ProfileIds @($Profiles.XboxBT, $Profiles.Xbox360)
    try {
        Wait-Ready -Proc $proc2
        # Also exercise a swap on this second run to confirm the
        # recreated devnodes are functional, not empty shells.
        Send-Cmd -Proc $proc2 -Cmd ('0 ' + $Profiles.Xbox360);   Wait-CascadeSettle
        Send-Cmd -Proc $proc2 -Cmd ('1 ' + $Profiles.XboxBT);    Wait-CascadeSettle
    } finally {
        Stop-HMTestProcess -Proc $proc2 | Out-Null
    }
}

# S14: Rapid swaps without settle. Stdin commands queued back-to-back,
# no PowerShell sleep between them. The test app processes them
# sequentially but with zero gap. Stress-tests the per-controllerIndex
# teardown gate and reentrancy in Setup/Teardown.
function Scenario-RapidSwaps-NoSettle {
    $proc = Start-HMTestProcess -ProfileIds @($Profiles.Xbox360)
    try {
        if (-not (Wait-CreateBound -ProfileId $Profiles.Xbox360 -Proc $proc)) { throw $script:NoCreateMessage }
        Wait-Ready -Proc $proc

        # Queue 4 swap commands with no inter-command sleep. Each one
        # processes after the prior LiveSwap returns synchronously; no
        # external pacing.
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.XboxBT)
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.Xbox360)
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.XboxBT)
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.Xbox360)
        # Send-Cmd returns once the app has run each swap, so all four
        # are done here.
        Wait-CascadeSettle
    } finally {
        Stop-HMTestProcess -Proc $proc | Out-Null
    }
}

# S15: 6-controller mixed baseline. Beyond XInput's 4-slot limit. Tests
# slot-allocator skip behavior + ContainerID encoding for higher
# indices. Documented as the HM "6-controller baseline" use case.
function Scenario-Multi-SixControllers {
    $proc = Start-HMTestProcess -ProfileIds @(
        $Profiles.Xbox360, $Profiles.XboxBT,
        $Profiles.DualSense, $Profiles.SwitchPro,
        $Profiles.XboxOneBT, $Profiles.DualSenseBT
    )
    try {
        Wait-Ready -Proc $proc
        # Swap a slot beyond XInput's 4 to verify high-index ContainerID
        # encoding and teardown behave correctly.
        Send-Cmd -Proc $proc -Cmd ('5 ' + $Profiles.Xbox360);   Wait-CascadeSettle
    } finally {
        # Multi-controller graceful shutdown can take longer.
        Stop-HMTestProcess -Proc $proc -GracefulMs 60000 | Out-Null
    }
}

# S16: Same-VID-PID family swap. xbox-360-wired and xbox-360-arcade-stick
# both report 045E:028E but have different profile metadata
# (ProductString, descriptor details). Tests the registry-reuse path
# when only profile-level metadata differs.
function Scenario-Single-SameVidPid {
    $proc = Start-HMTestProcess -ProfileIds @($Profiles.Xbox360)
    try {
        if (-not (Wait-CreateBound -ProfileId $Profiles.Xbox360 -Proc $proc)) { throw $script:NoCreateMessage }
        Wait-Ready -Proc $proc

        # xbox-360-arcade-stick: same 045E:028E as xbox-360-wired.
        Send-Cmd -Proc $proc -Cmd '0 xbox-360-arcade-stick';     Wait-CascadeSettle
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.Xbox360);    Wait-CascadeSettle
    } finally {
        Stop-HMTestProcess -Proc $proc | Out-Null
    }
}

# S17: Force-kill mid-cascade. The trickiest force-kill timing: kill
# the test process while a Series BT teardown is still in flight.
# Phantoms left by a hard kill at this exact moment have the worst
# chance of surviving the next session's RemoveAllVirtualControllers.
#
# Send-Cmd waits for the app's acknowledgment, which comes once the swap
# has finished, so the swap goes in without waiting for it, and the kill
# lands the moment the present devnodes first change: the BT pad's HID
# child has gone and its teardown is under way. On the bench that change
# came 43 to 129 ms after the command and the app was dead 13 to 17 ms
# later, inside the teardown, where the whole swap takes about 700 ms. A
# tree kill through taskkill took 1.4 to 1.6 s to land and missed the
# swap, so the app goes first, as a crash takes it, and its tree after.
# The app reads stdin only once its controller exists, and an xinputhid
# create returns once XInput reports the pad's slot, so the resume's
# acknowledgment is the bind the old 6 s sleep waited for. After the kill
# the present devnodes last changed 31 ms later on the bench, so three
# reads 50 ms apart that agree replace the 5 s sleep, which stays the
# limit.
#
# A USB/IP controller's teardown is the other shape. The SDK's part is the
# host controller's plugout and the device's own stop, about 2 ms plus a
# plugout of 0.5 to 22 ms, and it ends before Windows removes any of the
# device's devnodes. The app then creates the next device while Windows
# removes the persona. The kill therefore keys on the swapped pad's own
# devnodes, read one by one through CM_Locate_DevNodeW, which takes
# microseconds where a read of every devnode takes 10 ms and more: the
# app dies the moment the first of them leaves. On HIDMaestro's driver
# that is the moment the whole-set read caught before, the BT pad's HID
# child gone, seen sooner: on the Celeron 108 to 155 ms after the swap,
# with one of the pad's two devnodes still present. On USB/IP Windows
# removes the persona's devnodes together, and the kill came 27 to 63 ms
# after the swap with none of the persona's six devnodes and none of the
# next pad's present: inside the swap, after the plugout and before the
# next device enumerates, where a crash leaves the next import cut short,
# the host controller's re-attach attempts for a server that is gone, and
# an owner record of a dead program. The whole-set read never saw a
# USB/IP device change before HMDevnodes.ps1 counted personas, so the
# kill fell at its 5 s limit, after the swap. A second pass runs that
# shape with USB/IP profiles, so every machine kills inside both. Each
# pass prints how many of the pad's devnodes and of the next pad's were
# present when the kill was sent, which shows where it landed.
function Invoke-KillMidTeardown {
    param([Parameter(Mandatory)][string]$From, [Parameter(Mandatory)][string]$To,
          [Parameter(Mandatory)][string]$Next, [string]$AppBackend = $script:AppBackend)
    # Get-HMPresentDevnodes returns its list as one object, so each read
    # is assigned or parenthesized before its devnodes are walked.
    $before = Get-HMPresentDevnodes
    $proc1 = Start-HMTestProcess -ProfileIds @($From) -AppBackend $AppBackend
    $own = @()
    $sw = $null
    $stillPresent = -1
    $newDevnodes = -1
    try {
        if (-not (Wait-CreateBound -ProfileId $From -Proc $proc1)) { throw $script:NoCreateMessage }
        Wait-Ready -Proc $proc1
        # The swapped pad's own devnodes: what the app's create added.
        $own = @((Get-HMPresentDevnodes) | Where-Object { $before -notcontains $_ })
        if ($own.Count -eq 0) { throw ($From + ' brought no devnode to watch for the kill') }

        # Kick off the swap without waiting for it.
        $devInst = [uint32]0
        Send-Cmd -Proc $proc1 -Cmd ('0 ' + $To) -NoWaitAck
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $limit = HMScaleMs 5000
        $gone = $false
        while (-not $gone -and $sw.ElapsedMilliseconds -lt $limit) {
            foreach ($id in $own) {
                if ([CMxz]::CM_Locate_DevNodeW([ref]$devInst, $id, [uint32]0) -ne 0) { $gone = $true; break }
            }
            if (-not $gone) { [System.Threading.Thread]::Yield() | Out-Null }
        }
    } finally {
        # Hard-kill while teardown still in flight.
        if (-not $proc1.HasExited) { try { $proc1.Kill() } catch {} }
        if ($sw) {
            $killMs = $sw.ElapsedMilliseconds
            $stillPresent = @($own | Where-Object { (Get-DevnodeState $_) -eq 'PRESENT' }).Count
            $newDevnodes = @((Get-HMPresentDevnodes) | Where-Object { $before -notcontains $_ -and $own -notcontains $_ }).Count
        }
        Stop-HMProcessTree -Proc $proc1
        $proc1.WaitForExit(5000) | Out-Null
    }
    Write-Host ('    {0} to {1}: killed {2} ms after the swap, {3} of the pad''s {4} devnodes still present, {5} of the next pad''s' -f `
        $From, $To, $killMs, $stillPresent, $own.Count, $newDevnodes)

    # Wait for any in-flight kernel work to complete or stall.
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $prev = $null
    $count = 0
    while ($sw.ElapsedMilliseconds -lt (HMScaleMs 5000)) {
        $cur = Get-HMPresentKey
        if ($cur -eq $prev) {
            $count++
            if ($count -ge 2) { break }
        } else {
            $count = 0
            $prev = $cur
        }
        Start-Sleep -Milliseconds (HMScaleMs 50)
    }

    # Fresh session should reliably clean up whatever was left in mid-
    # cascade state.
    $proc2 = Start-HMTestProcess -ProfileIds @($Next) -AppBackend $AppBackend
    try {
        Wait-Ready -Proc $proc2
    } finally {
        Stop-HMTestProcess -Proc $proc2 | Out-Null
    }
}

function Scenario-ForceKill-MidCascade {
    Invoke-KillMidTeardown -From $Profiles.XboxBT -To $Profiles.Xbox360 -Next $Profiles.SwitchPro
    # The USB/IP shape: a composite with audio and HID interfaces, swapped
    # for a single-interface persona, and a new process whose first device
    # is that persona again, so it imports at the bus id the killed
    # program's re-attach attempts name.
    # Both are profiles only the USB/IP backend presents, so this pass asks
    # for Auto when the run asks for UMDF2, as a program would.
    $usbipPass = if ($script:AppBackend -eq 'umdf2') { 'auto' } else { $script:AppBackend }
    Invoke-KillMidTeardown -From $Profiles.UsbipComposite -To $Profiles.UsbipSingle -Next $Profiles.UsbipSingle -AppBackend $usbipPass
}

# S18: Alternating multi-target swap pattern (A->B->A->C->A). Stresses
# the per-call atomic suffix allocator and verifies that revisiting a
# prior profile after intervening swaps does not collide with stale
# session state.
function Scenario-Single-AlternatingPattern {
    $proc = Start-HMTestProcess -ProfileIds @($Profiles.Xbox360)
    try {
        if (-not (Wait-CreateBound -ProfileId $Profiles.Xbox360 -Proc $proc)) { throw $script:NoCreateMessage }
        Wait-Ready -Proc $proc

        # A=Xbox360, B=XboxBT, C=DualSense.
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.XboxBT);    Wait-CascadeSettle  # A->B
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.Xbox360);   Wait-CascadeSettle  # B->A
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.DualSense); Wait-CascadeSettle  # A->C
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.Xbox360);   Wait-CascadeSettle  # C->A
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.XboxBT);    Wait-CascadeSettle  # A->B
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.Xbox360);   Wait-CascadeSettle  # B->A
    } finally {
        Stop-HMTestProcess -Proc $proc | Out-Null
    }
}

# S19: Rapid multi-slot swap (closest stdin proxy for PadForge's
# concurrent Task.Run async-dispose path during ApplyAscendingIndex
# Preemption). Queues swaps for 4 different slots back-to-back with no
# pacing. The test app's stdin processor is single-threaded so the
# swaps serialize, but the kernel cascade work for each previous swap
# may still be in flight when the next one starts; the per-controller
# Index teardown gate must serialize correctly.
function Scenario-Multi-RapidMultiSlotSwap {
    $proc = Start-HMTestProcess -ProfileIds @(
        $Profiles.Xbox360, $Profiles.Xbox360,
        $Profiles.Xbox360, $Profiles.Xbox360
    )
    try {
        Wait-Ready -Proc $proc

        # Queue 4 swaps for 4 different slots with no inter-command sleep.
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.XboxBT)
        Send-Cmd -Proc $proc -Cmd ('1 ' + $Profiles.DualSense)
        Send-Cmd -Proc $proc -Cmd ('2 ' + $Profiles.SwitchPro)
        Send-Cmd -Proc $proc -Cmd ('3 ' + $Profiles.XboxOneBT)
        # Send-Cmd returns once the app has run each swap, so all four
        # are done here.
        Wait-CascadeSettle
    } finally {
        Stop-HMTestProcess -Proc $proc -GracefulMs 60000 | Out-Null
    }
}

# S20: Explicit HMContext.Dispose cascade with a heterogeneous mix.
# Every prior scenario's `quit` exercises HMContext.Dispose implicitly,
# but only with up-to-4 controllers. This one stresses the per-controller
# parallel-dispose path with every kind of device at once: an XUSB
# companion with the pad's HID parent below it, the software devices of
# two xinputhid pads, and a plain pad's software device. The parallel
# cascade in HMContext.DisposeControllersInParallel must correctly tear
# down every kind without cross-stack interference.
function Scenario-Multi-HeterogeneousCascade {
    $proc = Start-HMTestProcess -ProfileIds @(
        $Profiles.Xbox360,    # XUSB companion, the HID parent below it
        $Profiles.XboxBT,     # SWD gamepad-companion (xinputhid)
        $Profiles.XboxOneBT,  # SWD gamepad-companion (xinputhid, alt INF)
        $Profiles.DualSense   # plain HID under SWD, no companions
    )
    try {
        Wait-Ready -Proc $proc
        # No swaps; we want to test the simultaneous-dispose path that
        # only fires on `quit` / context-Dispose.
    } finally {
        Stop-HMTestProcess -Proc $proc -GracefulMs 60000 | Out-Null
    }
}

# S21: Custom profile create + idle + quit. Smallest possible exercise of
# the PadForge-style custom profile path: HMProfileBuilder-built profile
# with a synthesized HidDescriptor, faux VID/PID (BEEF:F000), no
# embedded driver-mode hints. Verifies the SDK can create, run, and
# tear down a runtime-built profile through the same path as any
# embedded one.
function Scenario-Custom-CreateIdle {
    $proc = Start-HMTestProcess -ProfileIds @($Profiles.Custom)
    try {
        Wait-Ready -Proc $proc
    } finally {
        Stop-HMTestProcess -Proc $proc | Out-Null
    }
}

# S22: Custom-profile swap cycle. Custom <-> embedded profile, multiple
# rounds. Catches: registry-reuse path for a custom-VID/PID device,
# suffix allocator handling for BEEF:F000, and any code path that
# special-cases embedded profiles vs runtime-built ones.
function Scenario-Custom-SwapCycle {
    $proc = Start-HMTestProcess -ProfileIds @($Profiles.Custom)
    try {
        Wait-Ready -Proc $proc
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.Xbox360);   Wait-CascadeSettle
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.Custom);    Wait-CascadeSettle
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.XboxBT);    Wait-CascadeSettle
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.Custom);    Wait-CascadeSettle
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.DualSense); Wait-CascadeSettle
        Send-Cmd -Proc $proc -Cmd ('0 ' + $Profiles.Custom);    Wait-CascadeSettle
    } finally {
        Stop-HMTestProcess -Proc $proc | Out-Null
    }
}

# S23: Multi-controller mix including the custom profile. A full
# representative consumer config: Xbox 360 wired, Xbox Series BT,
# DualSense, Switch Pro, and a PadForge-style custom -- all five
# families/families-equivalents at once. Then a swap targeting the
# custom slot to verify it tears down clean alongside the rest.
function Scenario-Multi-CustomInMix {
    $proc = Start-HMTestProcess -ProfileIds @(
        $Profiles.Xbox360,
        $Profiles.XboxBT,
        $Profiles.DualSense,
        $Profiles.SwitchPro,
        $Profiles.Custom
    )
    try {
        Wait-Ready -Proc $proc
        # Swap the custom slot through a couple of family transitions.
        Send-Cmd -Proc $proc -Cmd ('4 ' + $Profiles.Xbox360);   Wait-CascadeSettle
        Send-Cmd -Proc $proc -Cmd ('4 ' + $Profiles.Custom);    Wait-CascadeSettle
    } finally {
        Stop-HMTestProcess -Proc $proc -GracefulMs 60000 | Out-Null
    }
}

# S24: PID Force Feedback shared-section round-trip. Verifies that
# HMController.PublishPidPool and PublishPidState write the bytes the
# driver answers a program's feature reads with. The probe creates its own
# controller, opens the named section (Global\HIDMaestroPidState{N})
# directly, and asserts every published field, a RAM size above 32767
# published as 32767. Its descriptor declares no PID Block Load and no PID
# Pool, so it has no section until the program's first PID call and its
# Pool read fails until a pool is published. The driver numbers effects 1
# to 4, takes a freed number back and gives it out again, and answers a
# full pool of 4 with number 5 (issue #16).
function Scenario-PidFfb-RoundTrip {
    $probe = Join-Path $PSScriptRoot '..\probes\pid_ffb_roundtrip\bin\Release\net10.0-windows10.0.26100.0\PidFfbRoundtrip.exe'
    $probe = [System.IO.Path]::GetFullPath($probe)
    if (-not (Test-Path $probe)) {
        throw "pid_ffb_roundtrip probe not built. Run: dotnet build test/probes/pid_ffb_roundtrip -c Release"
    }
    $p = Start-Process -FilePath $probe -PassThru -NoNewWindow
    $null = $p.Handle
    Wait-Exit -Proc $p -What (Split-Path $probe -Leaf)
    if ($p.ExitCode -ne 0) {
        throw "PidFfbRoundtrip exited $($p.ExitCode)"
    }
}

# S25: PID FFB alloc/free + pool exhaustion + multi-controller independence.
# Where S24 goes through the reports one at a time, S25 covers:
#   - PublishPidBlockLoad, which replaces the Block Load report and hands
#     out no number.
#   - Two controllers with a Global\HIDMaestroPidState{N} section, a pool
#     and effect numbers each.
#   - The folder %PROGRAMDATA%\HIDMaestro for the driver's file trace
#     (HMAESTRO_TRACE=1).
#   - The numbers 1 to 40 of a pool of 40, the 41st effect answered with 41
#     and Full, and a number given back through HidD_SetFeature,
#     HidD_SetOutputReport and WriteFile, which is DirectInput's way.
#   - Device Control's Device Reset by WriteFile: every number free, the
#     state naming no effect with actuators enabled, power and switches as
#     published.
function Scenario-PidFfb-AllocFree {
    $probe = Join-Path $PSScriptRoot '..\probes\pid_ffb_alloc_free\bin\Release\net10.0-windows10.0.26100.0\PidFfbAllocFree.exe'
    $probe = [System.IO.Path]::GetFullPath($probe)
    if (-not (Test-Path $probe)) {
        throw "pid_ffb_alloc_free probe not built. Run: dotnet build test/probes/pid_ffb_alloc_free -c Release"
    }
    $p = Start-Process -FilePath $probe -PassThru -NoNewWindow
    $null = $p.Handle
    Wait-Exit -Proc $p -What (Split-Path $probe -Leaf)
    if ($p.ExitCode -ne 0) {
        throw "PidFfbAllocFree exited $($p.ExitCode)"
    }
}

# S26: PID FFB end-to-end via FfbTest, a SharpDX DirectInput program from
# the vJoy-Brunner clone, in test/probes/pid_setusages_probe/FfbTest.
#
# The probe creates a controller with HidDescriptorBuilder.AddPidFfbBlock's
# block and runs FfbTest against it (issue #16). It passes when FfbTest
# makes and starts a constant force, the force's strength and its start
# reach OutputReceived, and every report names an effect that a Set Effect
# set, by its number. Before any of it the probe checks that a gamepad
# takes the block as a joystick does. S117 plays the rest of DirectInput's
# force feedback, in 32-bit and 64-bit games.
function Scenario-PidFfb-FfbTest {
    $probe = Join-Path $PSScriptRoot '..\probes\pid_setusages_probe\bin\Release\net10.0-windows10.0.26100.0\PidSetUsagesProbe.exe'
    $probe = [System.IO.Path]::GetFullPath($probe)
    if (-not (Test-Path $probe)) {
        throw "pid_setusages_probe not built. Run: dotnet build test/probes/pid_setusages_probe -c Release"
    }
    $p = Start-Process -FilePath $probe -PassThru -NoNewWindow
    $null = $p.Handle
    Wait-Exit -Proc $p -What (Split-Path $probe -Leaf)
    if ($p.ExitCode -ne 0) {
        throw ("PidSetUsagesProbe exited " + $p.ExitCode + " - Constant Force CreateEffect did not succeed")
    }
}

# S27: Xbox 360 wired d-pad XInput round-trip. Closes issue #19. Submits each
# HMHat direction via HMController.SubmitState on an xbox-360-wired virtual,
# reads XInputGetState through xinput1_4 -> xusb22.sys -> IOCTL_XUSB_GET_STATE,
# and asserts wButtons.DPAD_* matches the expected mask. Pre-v1.3.3 the SDK
# never wrote the 4-bit hat into the GIP buffer's btnHigh, so the companion's
# (btnHigh >> 2) & 0x0F always read zero and wButtons.DPAD_* never fired.
function Scenario-Xbox360-Dpad-XInput {
    $probe = Join-Path $PSScriptRoot '..\probes\xbox_dpad_xinput_check\bin\Release\net10.0-windows10.0.26100.0\XboxDpadXInputCheck.exe'
    $probe = [System.IO.Path]::GetFullPath($probe)
    if (-not (Test-Path $probe)) {
        throw "xbox_dpad_xinput_check not built. Run: dotnet build test/probes/xbox_dpad_xinput_check -c Release"
    }
    $p = Start-Process -FilePath $probe -PassThru -NoNewWindow
    $null = $p.Handle
    Wait-Exit -Proc $p -What (Split-Path $probe -Leaf)
    if ($p.ExitCode -ne 0) {
        throw ("XboxDpadXInputCheck exited " + $p.ExitCode + " - one or more d-pad directions did not match expected wButtons.DPAD_* mask")
    }
}

# S28: fine-grained hat encoder regression. Pure encoder unit test - no virtual
# device, no driver install. Builds profiles via HidDescriptorBuilder with hat
# resolutions 8/16/360, encodes reports across all four HMGamepadState hat-input
# shapes (Hat enum, HatRaw, HatHundredths, HatDegrees), reads back the wire bytes
# and asserts each input shape produces the expected descriptor field value.
# Catches future regressions in the v1.3.4 priority chain or the legacy AddHat
# LogMax convention.
function Scenario-Hat-Resolution-Check {
    $probe = Join-Path $PSScriptRoot '..\probes\hat_resolution_check\bin\Release\net10.0-windows10.0.26100.0\HatResolutionCheck.exe'
    $probe = [System.IO.Path]::GetFullPath($probe)
    if (-not (Test-Path $probe)) {
        throw "hat_resolution_check not built. Run: dotnet build test/probes/hat_resolution_check -c Release"
    }
    $p = Start-Process -FilePath $probe -PassThru -NoNewWindow
    $null = $p.Handle
    Wait-Exit -Proc $p -What (Split-Path $probe -Leaf)
    if ($p.ExitCode -ne 0) {
        throw ("HatResolutionCheck exited " + $p.ExitCode + " - one or more hat-input shapes did not encode the expected descriptor bits")
    }
}

# Resolve a probe binary. RID-agnostic output ONLY (.../net*/<exe>):
# the 2026-07-21 audit converged every probe consumer on the plain
# `dotnet build` output because the freshness gate above hash-verifies
# exactly that flavor. Falling back to a bin/.../win-x64/ copy here
# would reopen the stale-flavor hole the gate exists to close (a
# leftover -r build could shadow the fresh output indefinitely).
function Resolve-ProbeBinary {
    param([string]$ProbeDir, [string]$Exe)
    $base = Join-Path $PSScriptRoot ('..\probes\' + $ProbeDir + '\bin\Release\net10.0-windows10.0.26100.0')
    $base = [System.IO.Path]::GetFullPath($base)
    $candidate = Join-Path $base $Exe
    if (Test-Path $candidate) { return $candidate }
    throw ("$ProbeDir not built. Run: dotnet build test/probes/$ProbeDir -c Release")
}

# S29: Sony BT Report 0x31 input encoder. Closes #20. Verifies the data-driven
# vendor-blob input encoder produces a correct 78-byte Report 0x31 with the
# expected stick / trigger / button / hat byte placement and a valid CRC32 footer
# (prefix [0xA1, 0x31] over bytes 1..73). Pre-v1.3.5 the SDK locked to Report 1
# and Steam Input / dualsense-tester saw a broken DualSense BT.
function Scenario-Sony-BT-Report31-Check {
    Invoke-Probe -Dir 'sony_bt_report31_check' -Exe 'SonyBtReport31Check.exe' `
                 -Message 'extended input encoder produced unexpected bytes for dualsense-bt-full'
}

# S30: Sony BT extendedOutputReport round-trip. Validates the inverse direction
# of the v1.3.5 vendor-blob codec: HMOutputEncoder.Encode(profile, fields) produces
# wire-format bytes whose declared fields land at the right offsets, the CRC32
# matches an independent computation with prefix [0xA2, 0x31], and decode(encode(x))
# preserves every declared field's value byte-for-byte.
function Scenario-Sony-BT-Output-Decode-Check {
    Invoke-Probe -Dir 'sony_bt_output_decode_check' -Exe 'SonyBtOutputDecodeCheck.exe' `
                 -Message 'output codec did not round-trip cleanly'
}

# S31: full Sony data-driven coverage. Validates the v1.3.5 vendor-blob blocks
# across the full Sony catalog: DS4 BT (Report 0x11) input + output round-trip
# with CRC32 prefix [0xA1, 0x11] / [0xA2, 0x11], DS5 USB (Report 0x02) output,
# and DS4 USB (Report 0x05) output. Closes the v1.3.5 scope on every Sony
# variant the SDK ships - DS5 BT, DS5 BT (full), DS5 Edge BT, DS4 v2 BT, DS5
# USB, DS5 Edge USB, DS4 v1 USB, DS4 v1 USB (full), DS4 v2 USB. Then what the
# seven DualSense profiles report about their adaptive triggers: each effect a
# host sets, at each stage of a pull, in every framing, and in the next report
# of a controller whose program submits nothing. A raw USB frame that leaves
# the status at zero is held to the same values.
function Scenario-Sony-Data-Driven-Coverage {
    Invoke-Probe -Dir 'sony_data_driven_coverage' -Exe 'SonyDataDrivenCoverage.exe' `
                 -Message 'the Sony codec or the DualSense trigger effects did not match'
}

# S32: v1.3.5 features + regression check. Combined probe covering every
# fix from the issue #21 PadForge spot-check rounds:
#   Round 3: USB Sony profiles can't trigger the codec hot path
#             (regression: per-frame VendorBlobCodec.EncodeInput at 250 Hz
#             on USB DS5 caused stick-jerkiness on ds.daidr.me)
#   Round 5: DS5 sensor byte positions (gyro/accel/sensorTimestamp shift +1
#             because Linux dualsense_input_report struct excludes report_id)
#   Round 6: DS4 BT armOn IDs are DS4-canonical (0x02/0xA3, not DS5's
#             0x05/0x09/0x20)
#   Round 7: DS4 BT versionNumber=0 so Chromium's
#             Dualshock4Controller::BusTypeFromVersionNumber routes vibration
#             through Report 0x11 BT instead of Report 0x05 USB
#   Round 8: DS5 Edge USB activeProfile=0x80 via inputDefaults overlay,
#             BT Edge same constant declared as a uint8 codec field with
#             initial=128 ordered before the CRC32 entry so it participates
#             in the checksum
#   Round 8b: SDK plumbing: ControllerProfile.InputDefaults +
#              InputBytePatch list, applied in BOTH SubmitState's legacy
#              branch AND SubmitRawReport (PadForge's USB path calls both
#              and the raw bytes would otherwise clobber the overlay)
#   Round 8c: Edge USB inputDefaults extended to bytes 50/51/52 = 0 to
#              override PadForge's SonyReportPackers Timer 2 counter at
#              data[48..51] (was leaking the counter's middle bytes into
#              triggerLevel and triggering isStickModuleLost ~94% of frames)
#   Feature 1: touchpad-finger / int16-le / uint32-le / bitfield /
#               uint8-battery codec types + sensor/touchpad/battery byte
#               positions in DS5 USB+BT
#   Feature 2: audio block declared in all 9 Sony extendedOutputReport
#               specs (DS5: headphoneVolume/speakerVolume/micVolume/
#               audioControlFlags; DS4: stereo headphoneVolumeLeft/Right
#               + micVolume/speakerVolume)
#   Feature 3: DS5 BT btTag uint8-rolling stride 16 (cycles 0x00..0xF0
#               then wraps; per-controller HMController.EncodeOutput
#               threads the auto-advancing counter)
function Scenario-V135-Features-Check {
    Invoke-Probe -Dir 'v135_features_check' -Exe 'V135FeaturesCheck.exe' `
                 -Message 'one or more v1.3.5 fix invariants regressed (see probe stdout)'
}

# S33: Trigger axis classifier regression (issue #22). Pure encoder unit test
# - no virtual device, no driver install. Builds the (1 stick, 1 trigger) and
# (2 sticks, 1 trigger) Custom-Extended layouts via HidDescriptorBuilder, plus
# a 4-axis DInput hand-rolled descriptor and the Xbox-360-wired Vx/Vy combined-Z
# layout, and asserts each shape's Z/Rz fields land in the right semantic slot
# AND that BuildReport writes the expected wire bytes. Pre-fix the lone trigger
# in case 1 was claimed as RightStickX (silent 0%), and the lone trigger in
# case 2 ran the Xbox 360 combined-Z formula and produced an inverted/offset
# wire value (75% rest -> 25% full press). Catches future regressions in the
# Z/Rz classifier or the lone-LeftTrigger encoder branch.
function Scenario-Trigger-Classifier-Check {
    Invoke-Probe -Dir 'trigger_classifier_check' -Exe 'TriggerClassifierCheck.exe' `
                 -Message 'one or more trigger-classifier invariants regressed (see probe stdout)'
}

# S34: end-to-end trigger-axis live wire check. Creates real virtual
# controllers via HMContext.CreateController for the (2 sticks, 2 triggers),
# (2 sticks, 1 trigger), and (1 stick, 1 trigger) PadForge custom shapes,
# submits state via HMController.SubmitState, opens the HID interface, and
# reads back the on-wire input report via HidD_GetInputReport. Closes the
# gap S33 left: S33 verifies BuildReportInto in isolation; S34 proves the
# whole SubmitState → BuildReportInto → shared memory → driver →
# HidClass round trip lands the trigger byte where the classifier said
# it would. The unit-only check passing while the live wire was broken is
# exactly the failure shape that hit the v1.3.6 release before catch.
function Scenario-Trigger-Live-Check {
    Invoke-Probe -Dir 'trigger_live_check' -Exe 'TriggerLiveCheck.exe' `
                 -Message 'end-to-end trigger wire fidelity regressed (see probe stdout)'
}

# S35: SideWinder Force Feedback 2 PID FFB end-to-end (v1.3.7).
#
# The real stick has its own report IDs for its force feedback reports
# (Create New Effect 0x01, Block Load 0x02, Pool 0x03, Block Free 0x0B,
# Device Control 0x0C). The profile keeps them in nativeDescriptor and adds
# 0x10 to each in the descriptor it presents, the IDs of AddPidFfbBlock.
# The SDK reads the IDs from the descriptor at the create
# (PidReportIdExtractor) and the driver goes by those.
#
# This scenario loads the embedded profile, creates a real virtual
# controller, publishes a Pool, sets Create New Effect and reads Block Load
# and Pool as DirectInput does on the way to a game's first effect.
#
# The offline run holds the descriptor's lists and report lengths against
# the real stick's and checks the numbers a game's effects get. Then it
# plays the host over the USB/IP wire against the SDK's own server and
# checks each answer to a PID request against the UMDF2 driver's. It
# creates no device.
function Scenario-Sidewinder-Ffb-Check {
    Invoke-Probe -Dir 'sidewinder_ffb_check' -Exe 'SideWinderFfbCheck.exe' `
                 -Message 'SideWinder PID FFB end-to-end regressed (see probe stdout)'
    Invoke-Probe -Dir 'sidewinder_ffb_check' -Exe 'SideWinderFfbCheck.exe' -Arguments 'offline' -Tag 'offline' `
                 -Message 'the SideWinder descriptor differs from the real stick, or the USB/IP device answered a PID request otherwise than the UMDF2 driver does (see probe stdout)'
}

# S36: arbitrary-axis addressing: HMAxis enum / ExtraAxes / AvailableAxes /
# AddAxis (v1.3.8). Pre-v1.3.8 HMGamepadState exposed only 4 sticks + 2 triggers,
# so flight-stick throttle sliders, separate brake/throttle/clutch pedals, HOTAS
# rudder pedals were unreachable from consumers even when the descriptor declared
# the field. v1.3.8 adds parallel HID-usage-keyed surfaces. This probe covers:
# (1) discovery on canonical catalog profiles surfaces the full descriptor axis
# set; (2) ExtraAxes wire-byte fidelity at the bit offsets/sizes the descriptor
# declares; (3) HidDescriptorBuilder.AddAxis round-trips through the parser; and
# (4) explicit-beats-implicit ordering when ExtraAxes and a semantic slot target
# the same field. No driver install, no virtual device.
function Scenario-Axis-Addressing-Check {
    Invoke-Probe -Dir 'axis_addressing_check' -Exe 'AxisAddressingCheck.exe' `
                 -Message 'HMAxis / ExtraAxes / AvailableAxes / AddAxis fidelity regressed (see probe stdout)'
}

# S37: layout audit (v1.3.9). For every catalog profile, verifies the
# layout block (when authored) schema-validates against the descriptor and
# every axis/button reference resolves. For profiles WITHOUT a layout
# block, asserts the classifier-fallback Sticks/Triggers lists are
# coherent, and the presentation plan of every catalog profile and of the
# builder cases (enumerator, hardware and compatible IDs, the companion
# and the steps around it) equals the probe's golden record but for the
# changes its change list names. Then every catalog report descriptor's
# input, output and feature lengths against hid-tools', the report and
# length the driver is given for each profile, and hand-made descriptors
# for Push and Pop, long items and the other items a descriptor walker can
# get wrong, and every catalog descriptor through Windows' own parser, the
# machine's hidparse.sys loaded into the probe, which refuses at the start
# what it refuses there. Those parts need no device. Last, live, with
# three controllers read in one window: genesis-nso as 0x3F, never 0x21,
# and microsoft-designer-keyboard's raw frame as its keyboard report 0x01
# (Raw Input), beside dualshock-4-v2's unchanged 0x01. Then the 5-byte
# wingman report. Then ps-move and xbox-360-flight-stick: each
# collection's HidP_GetCaps against the captured descriptor, and the
# input report with the trigger where the capture puts it. In session 0,
# as over SSH, Raw Input lists no device, and the keyboard's two Raw Input
# checks print [SKIP] while the rest run.
function Scenario-Layout-Audit-Check {
    Invoke-Probe -Dir 'layout_audit_check' -Exe 'LayoutAuditCheck.exe' `
                 -Message 'layout schema/descriptor mismatch (see probe stdout)'
    Invoke-Probe -Dir 'report_length_check' -Exe 'ReportLengthCheck.exe' `
                 -Message 'a report length or ID the SDK reads from a descriptor differs from the independent parser, or Windows refuses a catalog descriptor (see probe stdout)'
    Invoke-Probe -Dir 'report_length_check' -Exe 'ReportLengthCheck.exe' -Arguments 'live' -Tag 'live' `
                 -Message 'the driver sent a data-only frame under another report or at another length (see probe stdout)'
}

# S38: Sony BT axis-role regression (v1.3.13, #23). Asserts the Sony
# Bluetooth profiles' Profile.Sticks/Triggers resolve to the Sony-convention
# axis keys (right stick Z/Rz, triggers Rx/Ry) and that a Sony-convention
# state.Axes fill encodes through VendorBlobCodec with no right-stick/trigger
# swap. No driver install, no virtual device.
function Scenario-Sony-BT-Axis-Role-Check {
    Invoke-Probe -Dir 'sony_bt_axis_role_check' -Exe 'SonyBtAxisRoleCheck.exe' `
                 -Message 'Sony BT axis roles swapped or mis-resolved (see probe stdout)'
}

# S39: Foreign devnode survival regression (v1.3.16, #28). Creates two
# devices of other programs, a root-enumerated HIDClass devnode with
# HardwareID `root\VID_1234&PID_BEAD&REV_0222` (the vJoy shape) and a
# software device under SWD\VID_054C&PID_0CE6, the name a DualSense's
# parent has since 2.4.4. Then runs a full HM CreateController + Dispose
# cycle of a DualSense and asserts neither foreign device was disabled,
# uninstalled, renamed, given another ParentIdPrefix, or had
# ControllerIndex injected into its Device Parameters by any of the
# now-HwId-gated sweep paths in DeviceOrchestrator / DeviceNodeCreator /
# DeviceProperties / DeviceManager.
function Scenario-Foreign-Devnode-Survival-Check {
    Invoke-Probe -Dir 'foreign_devnode_survival_check' -Exe 'ForeignDevnodeSurvivalCheck.exe' `
                 -Message 'HM sweep mutated a foreign device (issue #28; see probe stdout)'
}

# S40: where each control of an Xbox 360 profile lands (v1.3.17, PadForge
# #130, and 2.4.4), with no device. Z, the axis both triggers move, which
# joy.cpl and DirectInput programs read, rests at 32768, goes up with the
# left trigger and down with the right one, as Windows' own driver has it,
# and Vx and Vy beside it carry each trigger alone. The trigger values come
# from the axes a program writes, Z and Rz or the ones the axisMap names.
# Then every control of the pads, the racing wheels, the flight stick and
# the guitars moved alone, in the HID report and in XInput.
function Scenario-Xbox-Combined-Trigger-Check {
    Invoke-Probe -Dir 'xbox_combined_trigger_check' -Exe 'XboxCombinedTriggerCheck.exe' `
                 -Message 'an Xbox 360 control is not where Windows'' own driver puts it, or a trigger lost its value (PadForge#130; see probe stdout)'
}

# Companion to S40. S40 exercises the HID descriptor lane (BuildReportInto's
# combined-Z synthesis). S41 exercises the GIP-buffer lane that drives every
# non-DirectInput API via the XUSB companion. The PadForge#130 follow-up
# (MultipadTester XInput / WGI / RawInput stuck at 0.5 even though joy.cpl
# was correct) was missed by S40 because S40 doesn't touch SubmitState's
# mlt / mrt resolution. S41 covers it.
function Scenario-Xbox-Gip-Trigger-Resolver-Check {
    Invoke-Probe -Dir 'xbox_gip_trigger_resolver_check' -Exe 'XboxGipTriggerResolverCheck.exe' `
                 -Message 'GIP-side trigger resolver regressed (PadForge#130 follow-up; see probe stdout)'
}

# --------------------------------------------------------------------
#  Composite USB personas and the bundled transport (issue #39)
# --------------------------------------------------------------------

function Scenario-Usb-Composite-Schema {
    Invoke-Probe -Dir 'usb_composite_schema_check' -Exe 'UsbCompositeSchemaCheck.exe' `
                 -Message 'a composite persona no longer matches its hardware dump, or a composite leaked into the UMDF2 path (see probe stdout)'
}

# S43 runs the probe twice: the checks that need no device (the audio
# engine, the connection owner lookup, the location match and the copy of
# gamecube-adapter the protocol GET_REPORT section imports), then the
# protocol against a live import. Both runs
# always run, and a failure of either is reported.
function Scenario-Usbip-Server-Protocol {
    $failed = @()
    try {
        Invoke-Probe -Dir 'usbip_server_check' -Exe 'UsbipServerCheck.exe' -Arguments '--offline' -Tag 'offline' `
                     -Message ('the USB/IP audio engine regressed offline: a wake event, event or timer left open at Dispose or when a thread does not start, ' +
                               'an exception thrown to the connection when its event thread does not start, a stale IsStreaming, ' +
                               'a change made before Dispose not raised, more than one waiting write per control, ' +
                               'a failed start missing from the diagnostic log, its event thread not counted as its own, ' +
                               'a stream that starts with older sound, loses some or is on the wrong clock, ' +
                               'a question to Windows for that clock that stops input, control requests or sound, ' +
                               'a Dispose that waits out the input pump, a wrong connection owner, ' +
                               'an import service string matched to the wrong port, or a gamecube-adapter copy with getReport "input" that does not load or compile (see probe stdout)')
    } catch { $failed += $_.Exception.Message }
    try {
        Invoke-Probe -Dir 'usbip_server_check' -Exe 'UsbipServerCheck.exe' `
                     -Message 'the USB/IP wire contract regressed (descriptors, HID both directions, isochronous pacing, unlink, a teardown racing Dispose, the import handshake, or a Dispose that does not wake the input pump), see probe stdout'
    } catch { $failed += $_.Exception.Message }
    if ($failed.Count -gt 0) { throw ($failed -join ' AND ') }
}

function Scenario-Usbip-Bundle-Deploy {
    Invoke-Probe -Dir 'usbip_bundle_check' -Exe 'UsbipBundleCheck.exe' `
                 -Message 'the bundled transport is missing, its hash no longer matches the pinned SHA-256, or the deploy path stopped refusing tampered bytes (see probe stdout)'
}

# The only scenario that needs the transport actually deployed. On a
# machine without it, the probe deploys it (that IS the thing under
# test). Exit 2 means the probe declined to run for an environmental
# reason and is reported as a skip rather than a failure.
# S46: Sony feature reports through the REAL UMDF2 driver. Two things at
# once: the calibration payload (#43) must be non-degenerate on the driver
# lane exactly as it is on the composite lane, and the Sony stub block must
# stay gated on VID 0x054C so a non-Sony profile declaring feature 0x02
# still gets its own report. The probe existed since the D3 audit but was
# never wired in, so neither property was gated before now.
function Scenario-Sony-Feature-Gate {
    Invoke-Probe -Dir 'sony_feature_gate_check' -Exe 'SonyFeatureGateCheck.exe' `
                 -Message 'Sony calibration is degenerate on the driver lane, or the VID gate regressed (see probe stdout)'
}

function Scenario-Switch2-Pro {
    Invoke-Probe -Dir 'switch2_pro_check' -Exe 'Switch2ProCheck.exe' `
                 -Message 'the Switch 2 Pro profile drifted from the two references it was reconstructed from (VIIPER ns2pro and SDL_hidapi_switch2), or the 12-bit stick packing / d-pad-as-buttons encoding regressed (see probe stdout)'
}

# S48: the Switch 2 Pro through a real SDL3, which is what v1.5.0 was
# withdrawn for asserting untested. Gates three separable properties that
# each broke once: the pad reaches SDL's joystick layer at all (it falls
# through to the Windows backend after SDL's own switch2 driver declines
# it), every button and axis carries live input (the profile streams its
# vendor report from the first frame rather than waiting for a handshake
# that never comes), and the profile's sdlMapping promotes it to the
# gamepad layer with the right roles. Skips itself when the sibling
# SDL3-build checkout is absent, which is the normal state on the Atom.
# S49: the DualSense mic mute and the Edge's four extras (issue #48).
# Wire-byte asserts on both encode paths against the layout SDL,
# DS4Windows, ds5-edge-relay and dualsense-tester agree on, plus the
# sentinel that stopped HMButton.Share aliasing onto PS. Offline, no
# device.
# S50: the virtual VR controller subsystem (issues #32, #51, #55).
# An offline phase runs first, on channels of the probe's own memory:
# submits from several threads never write a mixed frame, submits racing
# Dispose return or are refused with ObjectDisposedException, and nothing
# reads the channel Dispose released.
# Phase 1 always runs and pins the C# and C++ halves of the HIDMaestroVR
# IPC protocol to each other byte-for-byte, with the probe playing the
# driver's role, holds a HapticReceived handler past Dispose's join of the
# haptic reader in a child, and in another has a handler dispose its own
# controller. Phase 2 runs when a SteamVR install is present (the x64
# battery machines carry the Steam-free steamcmd install at C:\SteamVR,
# with the headless null-HMD rig config): registers the embedded OpenVR
# driver, boots the stack, and asserts controller enumeration, hand
# roles, legacy axis types, the haptic round trip, the consumer-restart
# cycle, and the #55 legacy GetControllerState lane via a spawned
# scene-app reader. Phase 2 prints [SKIP] and its condition where SteamVR
# is not installed, as on the ARM64 battery machine
# (test\regression\README.md, "Expected skips"). Where SteamVR
# is installed, a [SKIP] of phase 2 is a rig fault, not a pass: its
# condition must be read, the rig repaired, and the scenario re-run.
function Scenario-Vr-Controller-Smoke {
    Invoke-Probe -Dir 'vr_controller_smoke' -Exe 'VrControllerSmoke.exe' `
                 -Message 'the VR IPC protocol drifted between the C# and C++ mirrors, the OpenVR driver failed to register/load in SteamVR, the controllers stopped enumerating, or the haptic round trip broke (see probe stdout)'
}

function Scenario-Sony-Extra-Buttons {
    Invoke-Probe -Dir 'sony_extra_buttons_check' -Exe 'SonyExtraButtonsCheck.exe' `
                 -Message 'the Sony extra-button wire placement drifted: mic mute (0x04), Edge paddles/Fn (0x10-0x80) in the third buttons byte, or the -1 buttonMap sentinel regressed and Share aliases onto PS again (see probe stdout)'
}

function Scenario-Switch2-Pro-Sdl3 {
    Invoke-Probe -Dir 'switch2_pro_sdl3_check' -Exe 'Switch2ProSdl3Check.exe' `
                 -Message 'SDL no longer sees the Switch 2 Pro as a full gamepad: either it stopped reaching the joystick layer, an input stopped arriving, or the profile''s sdlMapping drifted from its descriptor''s button and axis order (see probe stdout)'
}

# S51: the three Valve composite personas (issue #56, from PadForge
# discussion #337) - the Steam Deck, the 2015 Steam Controller and the
# 2026 one SDL calls Triton. Pins their wire truth with no device and no
# elevation: the multi-HID-interface descriptor sets (each controller
# interface plus the keyboard and mouse its lizard mode drives), endpoint
# addresses and intervals against the real units' lsusb dumps, the report
# ids Triton's single interface carries, and the feature-stub tables that
# answer Steam's GET_REPORT interrogation.
function Scenario-Valve-Personas {
    Invoke-Probe -Dir 'valve_persona_check' -Exe 'ValvePersonaCheck.exe' `
                 -Message 'a Valve persona drifted: a descriptor set, an endpoint, a declared report id, the feature-stub answers Steam reads, or the 64-byte Neptune input frame (see probe stdout)'
}

# S52: the three Valve personas on the wire. Each is created for real,
# driven through SubmitState - the same call any consumer makes - and the
# frame is read back off the HID stack and checked against that device's
# own wire format (SteamDeckStatePacket_t, ValveControllerStatePacket_t,
# TritonMTUFull_t). S51 pins the descriptors and feature answers with no
# device; this pins that input actually reaches a consumer, which is the
# half that shipped broken. Submits no buttons, so nothing reaches the
# desktop even with a Steam desktop layout bound to the device. Since 2.0.2
# (issue #72) it also checks the calibrated motion words in SDL's axes, the
# pad pressure words, and each trigger's digital bit clear one count below
# the profile's triggerThreshold and set at it.
function Scenario-Valve-Wire {
    Invoke-Probe -Dir 'valve_wire_check' -Exe 'ValveWireCheck.exe' `
                 -Message 'a Valve persona stopped emitting correct input frames: sticks, triggers, trackpads, pad pressures, calibrated motion, trigger bits or the idle stream (see probe stdout)'
}

# S53: the three Valve personas through STOCK upstream SDL3. S52 decodes
# each frame with arithmetic copied out of SDL's drivers; this one hands the
# device to a real SDL3.dll built from libsdl-org/SDL and asks SDL what it
# sees. Those Steam drivers are the decoders Steam Input is built on, so a
# persona SDL binds, names and reads is one a Valve-aware consumer reads.
# Every rear button, both trackpad clicks and QAM land on the SDL gamepad
# button SDL documents for them, and the stick and grip touch sensors on its
# capacitive-sense readings. The calibrated motion fields read back as the
# vector submitted, and on the Deck and Triton a touch at pressure 0.25
# reads 0.25 and one at pressure 0 reads 1.0. Each persona's cadence
# follows: under 1 kHz, 250 Hz and 125 Hz submits, the sensor time SDL
# credits a report matches the time between reports at the HID layer
# (issue #72).
# SKIPs when the sibling SDL3-build/build-stock checkout is absent. The fork
# beside it deliberately skips HIDMaestro devices and is never used here.
function Scenario-Valve-Sdl {
    Invoke-Probe -Dir 'valve_sdl_check' -Exe 'ValveSdlCheck.exe' `
                 -Message 'stock SDL stopped reading a Valve persona: enumeration, the Valve driver binding, sticks, triggers, rear buttons, trackpads, pad pressure, touch sensors, motion or cadence (see probe stdout)' -SkipCodes 2
}

# S54: the three Valve personas against the REAL Steam client. S53 proves
# SDL's Steam drivers read them, and those drivers are what Steam Input is
# built on, but that is an argument rather than a measurement. This one
# measures it: each persona is handed to a running Steam client and Steam's
# own controller log is read back for the claim, the protocol it picked and
# the per-model config set it loaded (neptune, steamcontroller_gordon,
# triton), plus the absence of the hid_read-failure close an idle device
# used to produce. A second Deck and a second 2026 controller each get the
# config set named after the unit serial they serve over 0xAE, never the
# first unit's, and Steam sends the Deck TRIGGER_HAPTIC_PULSE (issue #72).
# Starts Steam with -silent and shuts it back down when it
# started it. Submits nothing, so nothing can reach the desktop through a
# Steam desktop layout. SKIPs when no Steam client is installed.
function Scenario-Valve-Steam {
    Invoke-Probe -Dir 'valve_steam_check' -Exe 'ValveSteamCheck.exe' `
                 -Message 'Steam stopped claiming a Valve persona, stopped classifying it as that model, dropped it after opening it, gave a second unit the first unit''s config set, or stopped sending the Deck haptic pulses (see probe stdout)' -SkipCodes 2
}

# S55: several Valve personas at once. S51-S54 each drive one device, so
# neither the three-different case nor the two-of-the-same case is covered
# by them. The second is the one that was broken: the Deck's serial comes
# from a real unit and Steam keys per-controller config off it, so a pair
# of Decks reporting one serial shared one configuration. Verified through
# stock SDL. SKIPs without a stock SDL3 build beside the repo.
function Scenario-Valve-Multi {
    Invoke-Probe -Dir 'valve_multi_check' -Exe 'ValveMultiCheck.exe' `
                 -Message 'Valve personas stopped coexisting: three models at once, two of one model, or the per-instance serial collapsed back to one value (see probe stdout)' -SkipCodes 2
}

# S56: the Triton raw path lands on the controller report (issue #58).
# The steam-controller-2 descriptor carries a lizard-mode mouse (0x40) and
# keyboard (0x41) ahead of its controller state (0x42), reproduced from the
# real hardware. SubmitRawReport prepended the FIRST report id, so every
# frame a consumer submitted arrived as a mouse report and tore the host's
# cursor across the screen. This reads the frames back off the HID stack
# and asserts the report id on all three submit forms, with a device-free
# negative control proving the old position rule still picks the mouse.
function Scenario-Valve-Raw-Path {
    Invoke-Probe -Dir 'valve_raw_path_check' -Exe 'ValveRawPathCheck.exe' `
                 -Message 'the Triton raw path stopped landing on its declared report id, or a frame went out as the lizard mouse again (see probe stdout)'
}

# S57: XUSB-companion virtuals are ONE WGI gamepad (issue #59, from
# PadForge discussion #378). A virtual Xbox 360 registered twice in
# Windows.Gaming.Input, so shell surfaces read every press twice. WGI
# counts a HID device to the XUSB device above it, so since 2.4.4 the pad's
# HID parent stands below its XUSB companion, as a real pad's HID device
# stands below its XUSB device. Three fresh cycles assert that order, one
# XUSB interface, one Gamepad, one RawGameController, XInput intact, the
# 10-button descriptor (xinputhid would give it 15) and one arrival of the
# HID device. A fourth asserts the same while another program has the new
# pad open. Thirty quick create-and-dispose cycles under one identity key
# then assert that no XInput slot reads connected again after Dispose
# returns.
function Scenario-Xusb-Wgi-Single {
    $probe = Resolve-ProbeBinary 'xusb_wgi_single_check' 'XusbWgiSingleCheck.exe'
    $p = Start-Process -FilePath $probe -PassThru -NoNewWindow
    $null = $p.Handle
    Wait-Exit -Proc $p -What (Split-Path $probe -Leaf)
    if ($p.ExitCode -ne 0) {
        throw ("XusbWgiSingleCheck exited " + $p.ExitCode + " - a 360-family virtual doubled in WGI again, its HID device is not below its XUSB companion, arrived twice or stopped reporting 10 buttons, XInput lost it, or its XInput slot came back after Dispose (see probe stdout)")
    }
}

# S45: a composite persona end to end through the real USB stack (issue
# #39), then a sweep with that controller still alive. The driver's own list
# names the receive way the create asked it for. The probe's offline run,
# which needs no device, checks that the sweep leaves the sections a live
# controller's threads and submits use, that a teardown stops a protocol
# tick or a PID call before it unmaps, and the bytes of an attach request
# for each layout. The third run takes a DualSense with sound and an Xbox
# 360 pad off five times while a program writes to them, then drops a
# device's connection, which has to come back. All three always run, and a
# failure of any is reported.
function Scenario-Usbip-E2E-Composite {
    $failed = @()
    try {
        Invoke-Probe -Dir 'usbip_e2e_check' -Exe 'UsbipE2ECheck.exe' -Arguments '--offline' -Tag 'offline' `
                     -Message ('a sweep released a live controller''s sections under its idle repeat, protocol clock, output reader, a submit or a PID call, ' +
                               'a protocol tick or a PID call wrote a section after the teardown, StopThreads left a thread running, ' +
                               'or an attach request holds a byte it should not (see probe stdout)')
    } catch { $failed += $_.Exception.Message }
    try {
        Invoke-Probe -Dir 'usbip_e2e_check' -Exe 'UsbipE2ECheck.exe' `
                     -Message 'a composite persona failed end to end through the real USB stack (enumeration, the owner of the import connection, the way the host controller receives, an import past full handshake slots, HID, audio endpoints, teardown, an attach racing the stale sweep or another import, a FramesReceived handler that disposed its controller and waited for the audio pump, or a sweep with a live controller), see probe stdout' -SkipCodes 2
    } catch { $failed += $_.Exception.Message }
    try {
        Invoke-Probe -Dir 'usbip_e2e_check' -Exe 'UsbipE2ECheck.exe' -Arguments '--plugout 5' -Tag 'plugout' `
                     -Message 'a plug-out under load hung or left a writer or a port behind, or a device whose connection dropped did not come back (see probe stdout)'
    } catch { $failed += $_.Exception.Message }
    if ($failed.Count -gt 0) { throw ($failed -join ' AND ') }
}

# S58: identity derivation (issue #60). No device. The default key
# reproduces the index-shaped ids, a consumer key derives deterministic
# and collision-free ids, and the USB serial a persona serves follows
# the identity: synthesized for the Sony composites, captured and varied
# for the Valve ones. Then the 0xCA rival scan on recorded device trees: a
# parent on the identity's ParentIdPrefix, or with its token, under any
# ROOT enumerator HIDMaestro creates parents under is removed, refused when
# its owner runs, and refused untouched when HIDMaestro does not own it,
# and every enumerator a catalog profile's plan makes a parent under is
# walked by the full cleanup's Device Parameters and HID orphan phases.
function Scenario-Identity-Derivation {
    Invoke-Probe -Dir 'identity_derivation_check' -Exe 'IdentityDerivationCheck.exe' `
                 -Message 'identity derivation changed: a default id, a keyed id, or a persona serial no longer derives as documented, or the ParentIdPrefix rival scan missed a rival (see probe stdout)'
}

# S59: identity battery (issue #60). One controller per family across
# five lives (two same-process cycles, two process restarts, one driver
# uninstall and reinstall) must keep its parent instance id,
# ParentIdPrefix, ContainerId, HID children, interface paths, DirectInput
# GUID, SDL3 path and USB serial. Every life also passes the empty-shell
# check (Service, interface, input, output, one WGI Gamepad and one XInput
# slot for the Xbox families). Plus overlap and a profile change at the
# same key. The reboot life is a manual `--compare` run against the
# baseline this scenario writes.
function Scenario-Identity-Battery {
    Invoke-Probe -Dir 'identity_battery_check' -Exe 'IdentityBatteryCheck.exe' `
                 -Message 'a virtual controller changed identity across its lives, or came back as an empty shell (see probe stdout)' -SkipCodes 2
}

# S60: the XUSB battery reply (issue #61). The reply carries a two-byte
# version word before the type and level, and packing them one byte early
# read back as NIMH at EMPTY, which SDL shows as a flat battery on every
# virtual pad. Three cycles assert the raw four bytes position by position,
# what XInputGetBatteryInformation hands a caller, and the SDL mapping over
# those values.
function Scenario-Xusb-Battery {
    Invoke-Probe -Dir 'xusb_battery_check' -Exe 'XusbBatteryCheck.exe' `
                 -Message 'a virtual pad no longer reports a wired, full battery to XInput (see probe stdout)' -SkipCodes 2
}

# S61: the driver catalogs and their signatures (issue #63, release 2.3.0).
# No device. Writes the catalogs of the x64 and the ARM64 driver package
# and of a WinUSB package with the SDK's own catalog writer and checks them
# with the probe's own ASN.1 reader. Where the WDK's Inf2Cat is installed it
# compares them with Inf2Cat's element for element. Elevated, it signs them
# and the binaries in process and verifies them, and where the Windows SDK's
# signtool is installed compares each signature byte for byte. Controls: a
# changed INF and a changed HWID are caught, a missing certificate throws.
# Exit 2 when every check passed but the signing part could not run (not
# elevated, or no certificate).
function Scenario-Driver-Catalog {
    Invoke-Probe -Dir 'driver_catalog_check' -Exe 'DriverCatalogCheck.exe' `
                 -Message 'a driver catalog or its signature differs from what Inf2Cat and signtool make, or does not verify (see probe stdout)' -SkipCodes 2
}

# S62: the 2026 Steam Controller persona against Steam's own firmware
# updater (issue #62). The updater lists a controller whose build stamp
# differs from the one its config names, and Steam notifies for each one
# listed. The persona is enumerated with Steam's build and not listed. The
# same persona answering with the v1.9.0 capture is listed, in the same
# run. Only the updater's read-only queries run.
function Scenario-Valve-Firmware {
    Invoke-Probe -Dir 'valve_firmware_check' -Exe 'ValveFirmwareCheck.exe' `
                 -Message 'Steam''s firmware updater offers the 2026 Steam Controller persona an update (see probe stdout)' -SkipCodes 2
}

# S63: DualShock 4 input reports against SDL and Linux (issue #64). Each
# of the five DS4 maps is encoded and read back at the offsets SDL's
# PS4StatePacket_t and Linux's dualshock4_input_report_common use, with the
# Bluetooth CRC, battery, touch and sensor timestamp. The live Bluetooth
# persona is armed with a feature read of 0x02 and its report 0x11 read off
# the HID stack, then handed to stock SDL3, which must keep reading input
# after it arms the persona, read 1 g and no rotation at rest, and read a
# near-zero trigger as released. SKIPs only the SDL part when the sibling
# SDL3-build/build-stock checkout is absent.
function Scenario-Ds4-Report {
    Invoke-Probe -Dir 'ds4_report_check' -Exe 'Ds4ReportCheck.exe' `
                 -Message 'a DualShock 4 report no longer matches what SDL and Linux read (see probe stdout)' -SkipCodes 2
}

# S64: the DualShock 3 with pressure-sensitive buttons (PadForge discussion
# 476). dualshock-3-full presents the form sixaxis.sys and DsHidMini's SXS
# mode present, which PCSX2 and RPCS3 read pressure from on Windows. The
# native report is checked against SDL, Linux and RPCS3 offsets; the live
# persona's joystick report and report 0 feature reply against DsHidMini's
# conversions; RPCS3's read sequence and output reports; and stock SDL3
# with PCSX2's sixaxis hint, which must see a PS3 controller with 16 axes
# and 11 buttons and read every pressure axis. The native-descriptor
# dualshock-3 must decode its output report 0x01 (issue #65) and send its
# native input report 0x01 (issue #78): every HMButton bit alone, each hat
# direction, the triggers at four values and the right stick at its corner,
# encoded offline and read back live with ReadFile, byte for byte against
# the offsets SDL's PS3 driver, hid-sony.c and DsHidMini read. SKIPs only
# the SDL part when the sibling SDL3-build/build-stock checkout is absent.
function Scenario-Ds3-Sixaxis {
    Invoke-Probe -Dir 'ds3_sixaxis_check' -Exe 'Ds3SixaxisCheck.exe' `
                 -Message 'the DualShock 3 persona no longer reads as a sixaxis.sys DS3 with pressure, or the native one stopped decoding its output report or sending its native input report (see probe stdout)' -SkipCodes 2
}

# S65: the Switch 2 Pro Controller composite persona (issue #66). The pad
# as a two-interface USB device: HID on interface 0 and a vendor bulk pair
# on interface 1, where a host sends the command protocol that starts it.
# The probe first plays the driver's side of the wire against a capture of
# a real pad: both descriptors, the Microsoft OS 1.0 requests, silence until
# command 03/0D, the command table, the flash image, one report every 4 ms,
# reports 0x09 and 0x05 and the motion gate. The live persona must then
# come up with HidUsb on interface 0 and WinUSB on interface 1 from its own
# descriptors, answer over WinUSB and decode rumble. Its bulk endpoints
# must reach Windows with the pad's 64-byte packets, and a bulk read that a
# program gives up must fail and hand over nothing. The PadForge fork's
# SDL3 with libusb must open it as a Nintendo Switch Pro Controller and read
# 1 g and 100 deg/s back within 1 percent. Two personas must each answer
# their own handle. Steam must open it and keep reading it. SKIPs the SDL
# parts without the sibling SDL3-build/build-unfiltered build, which is that
# fork with its HIDMaestro filter off, and the Steam part without a Steam
# client.
function Scenario-Switch2-Composite {
    Invoke-Probe -Dir 'switch2_composite_check' -Exe 'Switch2CompositeCheck.exe' `
                 -Message 'the Switch 2 Pro composite persona no longer matches a real pad on the wire, lost its WinUSB binding, or stopped satisfying SDL or Steam (see probe stdout)' -SkipCodes 2
}

# S66: registry keys a virtual shares with real devices of the same VID and
# PID (foundation-sunshine #1138). The probe plants a real pad's joy.cpl OEM
# key with OEMName, OEMData and Axes, OEM keys of pads the run never creates
# under the vendor prefixes the cleanup used to delete, a vendor's GameInput
# mapping and a table HIDMaestro wrote through v1.11.0, then creates and disposes
# virtuals of those identities, runs the full cleanup and a fresh context,
# and diffs. It then follows the GameInput table a code-built game pad
# holds, HMOemNameOverride against a live virtual in all four orders of
# claim and release, a per-user joy.cpl name an earlier release wrote,
# which the create of a profile that lists it in replacesJoystickNames
# deletes, and a consumer killed with its virtual alive. The
# probe exits 2, a skip, when another program that embeds HIDMaestro runs
# or holds an input section open, since its live part would remove that
# program's virtuals. A second run, --usb-ledger, follows what a USB/IP
# persona leaves: the usbflags value Windows keeps for its identity, put
# back as it was, and the device records it caused, named and removed.
function Scenario-Registry-Ownership {
    Invoke-Probe -Dir 'registry_ownership_check' -Exe 'RegistryOwnershipCheck.exe' `
                 -Message 'a registry key a real device owns was changed, a key HIDMaestro wrote outlived its virtual, or a per-user joy.cpl name an earlier release wrote stayed (see probe stdout)' `
                 -SkipCodes 2
    Invoke-Probe -Dir 'registry_ownership_check' -Exe 'RegistryOwnershipCheck.exe' -Arguments '--usb-ledger' -Tag 'usb-ledger' `
                 -Message 'a USB/IP persona left a usbflags value or a device record HIDMaestro did not put back or name (see probe stdout)' `
                 -SkipCodes 2
}

# S67: what WGI reads from a virtual pad (foundation-sunshine #1056). The
# XUSB Xbox 360 pad is the same-window positive control. A DualSense must
# stay a RawGameController with no GameInput key, as a real one is. A
# DualShock 4 v1 must read correctly at rest and on every control through
# the mapping Windows ships for it. A game pad built in code must hold the
# table while it lives, read correctly through it and drop it on dispose.
# A joystick built in code gets neither. The probe exits 2, a skip, before
# it creates anything while another elevated program that embeds
# HIDMaestro runs, PadForge for one, since that program shares the SDK's
# devices.
function Scenario-Wgi-Mapping {
    Invoke-Probe -Dir 'wgi_mapping_check' -Exe 'WgiMappingCheck.exe' `
                 -Message 'WGI reads a virtual pad differently from the real device, or a GameInput key outlived its virtual (see probe stdout)' `
                 -SkipCodes 2
}

# S68: another OpenVR driver registered under HIDMaestro's driver name,
# and HIDMaestro's own registration. OpenVR requires the name to be unique.
# HMVR.FindDriverNameConflicts lists every other folder SteamVR can see
# under it. The SDK writes the path registry itself, byte for byte as
# SteamVR's vrpathreg.exe does, and never runs that tool. The probe points
# VR_PATHREG_OVERRIDE at path registries of its own, so the real one is
# never touched. Elevated, it also points discovery at a SteamVR folder
# whose vrpathreg.exe is not a program and registers, and checks the write
# has the user's rights and no more and leaves the calling thread as it
# found it. It restores the two HKLM values it changes, and skips that part
# (exit 2) while SteamVR runs.
function Scenario-Vr-Driver-Conflict {
    Invoke-Probe -Dir 'vr_driver_conflict_check' -Exe 'VrDriverConflictCheck.exe' `
                 -Message 'a foreign OpenVR driver under the hidmaestro name went unreported, HIDMaestro reported its own, or its OpenVR registration differed from vrpathreg''s bytes, ran a file from the SteamVR folder, or wrote with more than the user''s rights (see probe stdout)' `
                 -SkipCodes 2
}

# S69: keyboard and mouse descriptors and packers, no devices (issue #67).
# Builder recipes that worked before build the same bytes, the new
# starters and their guards, the packers against bytes worked out by
# hand, and every catalog keyboard and mouse parsed, packed and read back.
function Scenario-Kbm-Descriptors {
    Invoke-Probe -Dir 'kbm_offline_check' -Exe 'KbmOfflineCheck.exe' `
                 -Message 'a keyboard or mouse descriptor parsed or packed wrong (see probe stdout)'
}

# S70: keyboards and mice through Raw Input (issue #67). Four mice with one
# VID and PID get four stable paths, bursts and four threads at 250 Hz lose
# no counts, absolute and extra-button mice, a keyboard's keys and LEDs, a
# consumer usage, every catalog keyboard and mouse starts as its kind, and a
# killed consumer's keys come up and its devices, keyboard included, go in
# the cleanup. A key held by a consumer that exits and disposes nothing
# comes up too. Moves the cursor and puts it back, and presses Scroll Lock
# twice.
#
# Exit 3, a skip: the probe runs in session 0, as over SSH, where Raw Input
# lists no device. Exit 2, also a skip: another program that embeds
# HIDMaestro runs, and the probe creates nothing beside it.
#
# The --dispose-ack run needs no Raw Input, so it tests keyboards in every
# session, session 0 included: a disposed keyboard delivers its release
# frame before the device goes. With a desktop it also reads F24 up in
# Windows after each Dispose. A keyboard unplugged too soon after the
# release leaves the key down in about half of them, so it takes eight.
#
# The --drop-held run closes the connection of a USB/IP keyboard, a keyboard
# without LEDs and a mouse with a key or button down. It goes up in Windows
# once the program lets go of it, while the device is away or after its
# return, and one pressed while the device is away arrives. From session 0
# the probe runs it in the session of the user signed in at the console, and
# with nobody signed in there, or the session locked, it is a skip, exit 3.
function Scenario-Kbm-Raw-Input {
    Invoke-Probe -Dir 'kbm_live_check' -Exe 'KbmLiveCheck.exe' `
                 -Message 'a virtual keyboard or mouse reached Raw Input wrong, lost input, or did not start (see probe stdout)' -SkipCodes 2, 3
    Invoke-Probe -Dir 'kbm_live_check' -Exe 'KbmLiveCheck.exe' -Arguments '--dispose-ack 8' -Tag 'dispose-ack' `
                 -Message 'a disposed keyboard did not deliver its release frame before it went, or left its key down (see probe stdout)' -SkipCodes 2
    Invoke-Probe -Dir 'kbm_live_check' -Exe 'KbmLiveCheck.exe' -Arguments '--drop-held' -Tag 'drop-held' `
                 -Message 'a key or mouse button stayed down in Windows after a USB/IP connection dropped, or one pressed meanwhile did not arrive (see probe stdout)' -SkipCodes 2, 3
}

# S71: programs that embed HIDMaestro, side by side on one machine. Each
# program is a peer process the probe drives, and the probe judges what
# they did from outside both. Its header lists every section. On a machine
# whose backend is USB/IP the sections whose subject is HIDMaestro's driver
# package or its events print their own condition, J too where Windows
# refuses the package, and the rest run on the backend each create
# resolves to.
function Scenario-Coexistence {
    # About 13 minutes on the devbox, so its hang deadline is some eight
    # times that, 105, which load or another program cannot reach.
    Invoke-Probe -Dir 'coexist_check' -Exe 'CoexistCheck.exe' -Arguments 'ABCDEFGHJKLMNOPQRSTUVWXYZ' -Tag 'coexistence' `
                 -Message 'two programs that embed HIDMaestro disturbed each other (see probe stdout)' -SkipCodes 2 -DeadlineSeconds 6300
}

# S72: everything the elevated SDK runs or hands to pnputil is staged under
# %ProgramFiles%\HIDMaestro\Staging in directories only Administrators and
# SYSTEM can write, a planted writable staging tree is repaired before use,
# and a staged file with the right length but the wrong bytes is replaced
# from the embedded copy. Section I of the coexistence probe, then its
# offline checks: whether a directory may be reset where it is, the refusal
# of one that may not be and cannot move, T6 at timeout scales 1, 1.5 and
# 2, the pin's opens and holds, the deploy's tools running from held files,
# the refusal of a foreign folder above Staging, the prune's keep-or-delete
# decision, and diagnostic files written as the user. On a machine whose
# backend is USB/IP no driver payload is staged, so section I prints its
# condition there and the offline checks run.
function Scenario-Protected-Staging {
    Invoke-Probe -Dir 'coexist_check' -Exe 'CoexistCheck.exe' -Arguments 'I' -Tag 'staging' `
                 -Message 'a staged file the elevated SDK runs was writable by a non-administrator or not checked by hash (see probe stdout)' -SkipCodes 2
    Invoke-Probe -Dir 'coexist_check' -Exe 'CoexistCheck.exe' -Arguments 'offline' -Tag 'staging-offline' `
                 -Message 'the offline staging checks failed (see probe stdout)'
}

# S73: usbip-win2's host controller on a clean machine, in Windows Sandbox
# started without a window. A composite create on a machine without
# usbip-win2 installs the host controller from the SDK's own package: one
# stamped host controller, its package and the install record, HIDMaestro's
# own filter service on that host controller's root hub alone, and nothing of
# usbip-win2's installer: no filter package, Apps entry, folder, task or
# shortcut. The composite enumerates and carries input. A planted uninstall
# entry does not stop the install and its uninstaller never runs. Two programs
# whose first composites arrive together install once. S45's and S65's probes
# then run in the same sandbox, all but audio content, which the sandbox's
# audio engine silences. Then a fresh sandbox for each of eight profiles, five
# on ARM64, has that profile be the first game controller its Windows installs:
# Windows restarts that controller's HID collection at its install, and
# first_create_check checks that what the create handed back
# stays as it is. One sandbox runs the usbip-win2 part of a full removal, an
# install cut short among its cases. Five more each start on a host controller
# of an older usbip-win2 with no device since Windows started, which a
# program's first create moves to the pinned release, whose root hub then runs
# HIDMaestro's filter: one program on 0.9.8.0 and one on 0.9.7.5, two at once,
# one beside a program that holds the host controller open, whose creates go
# through the older driver, and one after a move Windows refused, which the
# create finishes. The programs that create run under an administrator's
# account, as a user's do, and the one that holds the host controller open
# runs as SYSTEM. Exit 2 when Windows Sandbox is not available. The sandboxes
# are machines of their own, so the battery starts this probe before S01 and
# the slot collects its result.
function Scenario-Usbip-Clean-Install {
    $message = 'the usbip-win2 host controller install left a filter, Apps entry, folder, task or shortcut, broke a composite, ran a planted uninstaller, installed twice for two programs at once, a controller that was its Windows'' first game controller went away, restarted or lost its XInput slot after its create returned, a first create on an older usbip-win2 host controller failed or left it half moved, or the usbip-win2 removal took the wrong thing (see probe stdout)'
    # About four minutes, so a deadline of 45 minutes is far past
    # anything load or another program can cause.
    if ($script:S73Run) {
        $run = $script:S73Run
        $script:S73Run = $null
        Complete-BackgroundProbe -Run $run -Message $message -SkipCodes 2 -DeadlineSeconds 2700
    } else {
        Invoke-Probe -Dir 'usbip_install_check' -Exe 'UsbipInstallCheck.exe' -Message $message -SkipCodes 2 -DeadlineSeconds 2700
    }
}

# The smoke apps the aot_smoke probe publishes for this machine's
# architecture.
function Get-SmokeArch { Get-MachineArch }

# S74: HIDMaestro.Core in a NativeAOT app. The whole catalog loads, the
# driver installs, a UMDF2 controller and a USB/IP composite each deliver the
# submitted state to a HID read and raise OutputReceived for an output report,
# and both go away on dispose.
function Scenario-NativeAot-Smoke {
    Invoke-Probe -Dir 'aot_smoke' -Exe ('aot-' + (Get-SmokeArch) + '\AotSmoke.exe') -Arguments 'aot' -Tag 'aot' `
                 -Message 'HIDMaestro.Core failed in a NativeAOT app (see probe stdout)' -SkipCodes 2
}

# S75: the same in a trimmed, self-contained, single-file app.
function Scenario-SingleFile-Smoke {
    Invoke-Probe -Dir 'aot_smoke' -Exe ('trim-' + (Get-SmokeArch) + '\AotSmoke.exe') -Arguments 'trim' -Tag 'trim' `
                 -Message 'HIDMaestro.Core failed in a trimmed single-file app (see probe stdout)' -SkipCodes 2
}

# S76: source-generated JSON reads every profile into the same objects
# v1.12.0's reflection-based reading did. No device.
function Scenario-Json-Parity {
    Invoke-Probe -Dir 'json_parity_check' -Exe 'JsonParityCheck.exe' `
                 -Message 'a profile reads differently through source-generated JSON than v1.12.0 read it (see probe stdout)'
}

# S77: PnP notifications reach the SDK's create and dispose waits. Without
# them every wait still finishes, on its 50 ms re-checks, so only the count
# taken inside the SDK's callback shows they arrive. The count is split by
# filter kind so the device-interface filter is checked on its own. First,
# with no device, the removal test and the registration gate get recorded
# sequences through the SDK's hooks: a removal is complete, and its id may
# be registered again, only after the REMOVED notification and the PHANTOM
# record's removal, and no locate cancels a removal. The live part then
# requires every removal of three profiles' disposes, one of them also made
# under ROOT, to end with its devnode gone, and each devnode in the tree
# when its removal test started to leave on that notification. Between the
# two, with no device, a stand-in for hmswd.exe (swd_bound_check) shows that
# a software device's create and remove wait for the helper by the steps it
# prints, up to the SDK's bound to reach its close and 8 s for the close,
# run it once, and name why they failed, with the HRESULT, and that the
# deploy's pnputil adds get Windows' device installation time-out and fail
# when stopped. It shows as well that the removal of HIDMaestro's packages
# waits for this process's cleanup of removed devices' records, and runs a
# delete again when a record went during it. Its slow helper runs at scale
# 0.25, 5 s. Last, on the UMDF2 backend, a controller is disposed while a
# second handle keeps its HID child open, once with a holder that never
# reads and once with one that closes at its read error, each as the
# software device it is and under ROOT, where 2.4.3 made it and a
# touchscreen's parent still is: the device must go, and the next create at
# its identity must start. A create of the software device must start while
# the handle is still open too, and a create over a record left without its
# driver starts on a path of its own in both places. The same two holders
# keep an Xbox 360 pad, whose two devices must both go. Then a program with
# an Xbox 360 pad is killed, and the pad is taken down by a sweep and by the
# next create of its identity: its HID parent must leave by its own close,
# before the companion above it, and must not come back beside the next pad.
# In the last part six pads are created and disposed of twice each while
# Windows' own events are read: a Dispose removes every device of the pad
# once and starts none again. Then three pads are disposed of beside a
# running pad whose records have the same index, and that pad stays.
function Scenario-Pnp-Notify {
    Invoke-Probe -Dir 'pnp_notify_check' -Exe 'PnpNotifyCheck.exe' -Arguments 'offline' -Tag 'offline' `
                 -Message 'the removal test or the registration gate answered before a removal was complete (see probe stdout)'
    Invoke-Probe -Dir 'pnp_notify_check' -Exe 'PnpNotifyCheck.exe' -Arguments 'window-offline' -Tag 'window-offline' `
                 -Message 'a removal called on a thread that owns a window left a sent message unanswered, ran a posted one, or deadlocked (see probe stdout)'
    Invoke-Probe -Dir 'swd_bound_check' -Exe 'SwdBoundCheck.exe' -Arguments '0.25' `
                 -Message 'a software device create or remove stopped hmswd.exe before the SDK''s bounds, ran it more than once, or misstated why it failed, a stopped pnputil add passed, or a package delete ran into the cleanup of removed devices (see probe stdout)'
    Invoke-Probe -Dir 'pnp_notify_check' -Exe 'PnpNotifyCheck.exe' `
                 -Message 'PnP notifications stopped reaching the SDK''s waits (see probe stdout)' -SkipCodes 2
    Invoke-Probe -Dir 'pnp_notify_check' -Exe 'PnpNotifyCheck.exe' -Arguments 'veto' -Tag 'veto' `
                 -Message 'a controller whose HID child another program keeps open was not removed, or its records were broken (see probe stdout)' -SkipCodes 2
    Invoke-Probe -Dir 'pnp_notify_check' -Exe 'PnpNotifyCheck.exe' -Arguments 'killed' -Tag 'killed' `
                 -Message 'an Xbox 360 pad of a killed program was taken down in the wrong order, came back or stood in the way of the next one (see probe stdout)' -SkipCodes 2
    Invoke-Probe -Dir 'pnp_notify_check' -Exe 'PnpNotifyCheck.exe' -Arguments 'once' -Tag 'once' `
                 -Message 'a Dispose removed a device of its pad more than once, started one again on the way out, or took a device of another pad (see probe stdout)' -SkipCodes 2
}

# S78: what a build of the SDK carries. The release build must carry the
# driver and the USB/IP transport for x64 and ARM64 and the OpenVR driver,
# with no device involved. The probe's project build also makes a variant
# with HMSkipArm64 and HMSkipUsbip from a tree without an ARM64 or OpenVR
# driver. That variant must embed nothing stale, refuse what it lacks before
# any machine-wide step, and still run a UMDF2 controller on x64.
function Scenario-Build-Info {
    Invoke-Probe -Dir 'build_info_check' -Exe 'BuildInfoCheck.exe' -Arguments 'complete' -Tag 'complete' `
                 -Message 'the release build does not carry every payload, or carries a tool from a Windows kit (see probe stdout)'
    Invoke-Probe -Dir 'build_info_check' -Exe 'variant\BuildInfoCheck.exe' -Arguments 'variant' -Tag 'variant' `
                 -Message 'a build without the ARM64, USB/IP or OpenVR payload reported or refused the wrong thing (see probe stdout)' -SkipCodes 2
}

# S79: the Wii U GameCube adapter persona's bytes. Every catalog profile
# compiles as a device model, and copies of the persona with one mistake
# each (an unknown field type or semantic, a field wider than its block, a
# report past the extended lane, a rule longer than a packet, a null) are
# refused before anything machine-wide with a message naming the profile,
# the JSON path and the limit. The three 057E:0337 profiles carry the
# corrected descriptors and one Full, and the persona's device,
# configuration, string and report descriptors are a real WUP-028's as the
# persona serves them, as Windows enumerates them before any driver loads,
# and as libusb reads them through WinUSB after BindWinUsb. On a machine
# that refuses HIDMaestro's driver package, the persona serves the
# Microsoft OS string 0xEE after the bind.
function Scenario-GameCube-Descriptors {
    Invoke-Probe -Dir 'gc_descriptor_check' -Exe 'GcDescriptorCheck.exe' `
                 -Message 'the GameCube adapter persona served a byte a real WUP-028 does not (see probe stdout)' -SkipCodes 2
}

# S80: the adapter's protocol through WinUSB, as libusb hosts drive it:
# SET_PROTOCOL, no input before 0x13, each port's input, connection and
# rumble apart from the others, the origins, stalls and ignored commands,
# 0x15 and the port reset, and the 8 ms and 1 ms report rates. Runs the
# generic port and protocol model in process on exact clock ticks too.
function Scenario-GameCube-Protocol {
    Invoke-Probe -Dir 'gc_protocol_check' -Exe 'GcProtocolCheck.exe' `
                 -Message 'the GameCube adapter persona answered a command, a poll or a port change as a real WUP-028 does not (see probe stdout)' -SkipCodes 2
}

# S81: BindWinUsb puts WinUSB on one virtual adapter and no real one: the
# package ranks below input.inf, a second adapter stays on input.inf, and
# the bound devnode carries no reinstall flag. Dispose, and the reclaim
# after a killed program, flag the instance once its devnode is gone, so
# the next adapter on it installs by rank. An adapter arrives before the
# next program's reclaim and after it: one present before keeps WinUSB
# until it leaves. The package is x64's path. On a machine that refuses
# HIDMaestro's driver package the binding comes from Microsoft OS
# descriptors the persona serves, which the probe takes there by itself,
# and on x64 --os-descriptors runs that path after the package sections. A
# controller disposed while its device is unplugged for that binding ends
# the bind, and nothing is plugged in after it.
function Scenario-GameCube-WinUsb {
    $a = if ((Get-MachineArch) -eq 'x64') { '--os-descriptors' } else { '' }
    Invoke-Probe -Dir 'gc_winusb_check' -Exe 'GcWinUsbCheck.exe' -Arguments $a `
                 -Message 'the WinUSB binding reached a device it should not, or was not put back (see probe stdout)' -SkipCodes 2
}

# S82: Dolphin's and Slippi's own adapter code, compiled unmodified with the
# libusb each pins, reads all four ports, sends rumble to each wired port
# alone and none to a WaveBird, and sees a port leave and return. Measures
# submit-to-read latency and the delivered report rate at 8 ms and 1 ms.
function Scenario-GameCube-Dolphin {
    Invoke-Probe -Dir 'gc_dolphin_check' -Exe 'GcDolphinCheck.exe' `
                 -Message 'Dolphin or Slippi read the GameCube adapter persona wrong (see probe stdout)' -SkipCodes 2
}

# S83: the official SDL3 3.4.18 lists nothing for the adapter beside a
# DualShock 4 it lists, and SDL 3.4.18 built with libusb lists one gamepad
# per port with SDL's mapping, refuses rumble on a WaveBird and without
# rumble power, and sends each port's rumble to that port. Measures latency
# and the report rate as S82 does.
function Scenario-GameCube-Sdl {
    Invoke-Probe -Dir 'gc_sdl_check' -Exe 'GcSdlCheck.exe' `
                 -Message 'SDL listed, mapped or drove the GameCube adapter persona wrong (see probe stdout)' -SkipCodes 2
}

# S84: no submit path allocates: SubmitState and SubmitRawReport on a
# DualShock 4, SubmitState on an Xbox 360, SubmitKeyboard, SubmitMouse, and a
# GameCube adapter port's SubmitState and the controller's, each called
# thousands of times on a live controller. With an Xbox 360 up, the census
# walk reads HKLM's Enum keys without falling back and finds what the
# configuration manager lists, also over Enum keys it cannot read (scratch
# keys under HKCU, denied, deleted or gone).
# Then a USB/IP device's frames on each of its three send paths, the input
# pump, a protocol's poll clock and the Switch 2 Pro's report clock, and a
# DualSense composite's output and audio transfers, with no allocation in
# the median run.
function Scenario-Perf-Budget {
    Invoke-Probe -Dir 'perf_budget_check' -Exe 'PerfBudgetCheck.exe' -Arguments 'gate' -Tag 'gate' `
                 -Message 'a submit path allocated or the census missed a devnode (see probe stdout)' -SkipCodes 2
}

# S85: an exception a program's event handler throws stops nothing else. A
# throwing handler sits ahead of a counting one on OutputReceived,
# OutputDecoded and KeyboardLedsChanged: the counting handler gets every
# event, the keyboard's LED state follows Scroll Lock, and a Bluetooth
# DualSense still switches to report 0x31 on the feature read that arms it.
# An OutputReceived handler still running when Dispose's join gives up: the
# output thread ends once it returns and meets nothing Dispose released.
# An OutputReceived handler that disposes its own controller does not wait
# for its own thread, alone, with two others at once, or through
# HMContext.Dispose. The probe's offline run, which needs no device, checks
# the set dispose's threads and its AggregateException. Both runs always
# run, and a failure of either is reported.
function Scenario-Handler-Isolation {
    $failed = @()
    try {
        Invoke-Probe -Dir 'handler_isolation_check' -Exe 'HandlerIsolationCheck.exe' -Arguments 'offline' -Tag 'offline' `
                     -Message 'a set dispose from a handler moved the handler''s controller off its thread, or lost a callback failure from its AggregateException (see probe stdout)'
    } catch { $failed += $_.Exception.Message }
    try {
        Invoke-Probe -Dir 'handler_isolation_check' -Exe 'HandlerIsolationCheck.exe' `
                     -Message 'a throwing event handler stopped another handler or the SDK, or a handler that disposed its controller waited for its own thread (see probe stdout)' -SkipCodes 2
    } catch { $failed += $_.Exception.Message }
    if ($failed.Count -gt 0) { throw ($failed -join ' AND ') }
}

# S87: interop declarations and the method names in the SDK's text. No
# DllImport is left, SetupDiGetClassDevsW takes its Enumerator as the pointer
# it is, and every method a message or XML doc names exists as written. The
# live run creates an Xbox 360 persona, prints the SDK's own XInput slot
# wait line, and reads each of the four XInput slots through the SDK's
# XInputGetState declaration and through xinput.h's, which must agree, with
# a slot connected, inside a 10 s hang bound. Then it disposes the persona,
# requires its devnode gone within 5 s, and runs the phantom sweep, which
# must remove at least the one record the dispose leaves.
function Scenario-Interop-Decl {
    Invoke-Probe -Dir 'interop_decl_check' -Exe 'InteropDeclCheck.exe' -Arguments 'static' -Tag 'static' `
                 -Message 'an interop declaration or a method name in the SDK''s text is wrong (see probe stdout)' -SkipCodes 2
    Invoke-Probe -Dir 'interop_decl_check' -Exe 'InteropDeclCheck.exe' -Arguments 'live' -Tag 'live' `
                 -Message 'the SDK''s XInputGetState read a slot differently from xinput.h''s, or a SetupDiGetClassDevsW caller failed on a live controller (see probe stdout)' -SkipCodes 2
}

# S88: no device shortcut in the SDK or the drivers. With comments removed,
# no file or declared name (locals and parameters too) holds a device or
# vendor word outside the probe's allowed names, each allowed by its exact
# name in the file its path names. The words come from the catalog at run
# time (vendor folders, profile ids, names and product strings, less the
# generic words the probe lists with a reason) and match inside lowercase
# compounds too. No vendor or product ID is compared, matched, switched on,
# assigned to an expression named for an ID or passed where the parameter
# is one, as a literal, an expression of literals, a truncating cast, a
# parsed hex string, a constant or a local initialized from one, and a
# local assigned from an ID is an ID whatever its name. No catalog vendor
# ID appears as a hex literal of four or more digits, and no catalog ID as
# four bytes in a row, or as two compared bytes or a two-byte list beside
# or compared with an ID. No VID_ or PID_ digits appear in a string or in
# an INF model line with its [Strings] tokens read, except the INF lines
# the probe allows. No device name is compared, searched, given to a name
# or written into a regular expression, with strings folded across +,
# interpolation, string.Concat and adjacent C literals, except a removed
# spelling the probe allows in the file that refuses it. No catalog
# profile id is a string, and no profile field is set by one catalog profile
# alone unless the probe's table allows it, counted per key, per field type
# (a center on int16-le apart from one on uint8-axis), per value the SDK
# names (a string it compares the property with, an enum member it writes),
# and over the state block's fields too. No region is exempt: a frozen-compat
# marker in any spelling fails, and each region of 9bd6279's drivers that
# v2.0.0 deletes (the 24 device regions and the default device's five)
# fails while any of its token-stream prints is in a C or C++ source under
# driver\, third_party and any extension cl.exe takes included. The prints
# file is pinned by its SHA-256. A catalog profile the SDK embeds and does
# not load fails too. The probe prints every allowance and what remains of
# each region. It fails on 9bd6279's tree by design and passes once every
# device shortcut is profile data and every region is gone. Exit 2 when the
# source tree is not beside the probe, as on a staged machine.
function Scenario-Device-Shortcut {
    Invoke-Probe -Dir 'device_shortcut_check' -Exe 'DeviceShortcutCheck.exe' `
                 -Message 'device-specific code is in the SDK or a driver outside its allowed names (see probe stdout)' -SkipCodes 2
}

# S89: the device code still gives 9bd6279's bytes. device_oracle_check
# replays its nine cases (the SDK's submit and decode paths, the packers,
# the Switch 2 Pro responder, the USB/IP feature answers and input paths,
# the UMDF2 driver and companion compiled natively, and the physical
# descriptors of the reference clones as an extraction builds them) and
# compares every stream with its golden file. A difference passes only when
# changes.txt beside the probe lists it with the lane that made it and the
# reason, and a listed change that does not happen fails.
# Every profile, in the form it has on each backend, also gets its D-pad in
# the four ways a state can give it (Hat, HatDegrees, HatHundredths and
# HatRaw), and the four must give the same reports, also between two
# directions (hat-contract). Each of its sticks and triggers moved alone
# must leave the others at rest (slot-contract).
# Offline. Exit 2 when the golden files are not beside the probe, as on a
# staged machine. With the golden files present, a machine without the
# reference clones case 9 reads fails the scenario (exit 1), so the battery
# never passes with case 9 unreplayed.
function Scenario-Device-Oracle {
    Invoke-Probe -Dir 'device_oracle_check' -Exe 'DeviceOracleCheck.exe' -Arguments 'replay' `
                 -Message 'a device code path no longer gives the bytes its golden file records, a way to give the D-pad gives another report than Hat does, or a stick or trigger moves another one (see probe stdout)' -SkipCodes 2
}

function Scenario-Vendor-Blob-Golden {
    Invoke-Probe -Dir 'vendor_blob_golden_check' -Exe 'VendorBlobGoldenCheck.exe' -Arguments '' `
                 -Message 'a vendor-blob report no longer encodes or decodes to its golden bytes, or the codec vocabulary no longer reproduces the code it replaces (see probe stdout)'
}

# S94: every report program three ways. program_equivalence_check runs each
# catalog program, decoder and layout set through its generated kernel, the
# interpreter and a naive evaluator written from the design note, on random
# states and on DD-0's recorded inputs, then the review cases, the domain
# edges, a corpus of 1,000 random programs drawn at the probe's build from
# the seed pre-tag-validate passes and prints, the negative corpus, the
# planted defects, every validation rule with its JSON path, the binder's
# fallback and key order, a profile from outside the catalog, and the
# inlining of each program into the code that sends it. Once under the JIT
# and once in the NativeAOT build beside it, where every catalog program must
# bind its generated kernel through the hash computed at run time. Offline.
function Scenario-Program-Equivalence {
    Invoke-Probe -Dir 'program_equivalence_check' -Exe 'ProgramEquivalenceCheck.exe' -Arguments 'check' -Tag 'jit' `
                 -Message 'a report program gives different bytes on its generated, interpreted or naive path, or a validation rule names the wrong path (see probe stdout)'
    Invoke-Probe -Dir 'program_equivalence_check' -Exe ('aot-' + (Get-SmokeArch) + '\ProgramEquivalenceCheck.exe') -Arguments 'check' -Tag 'aot' `
                 -Message 'under NativeAOT, a report program gives different bytes or binds no generated kernel (see probe stdout)'
}

# S95: the protocol engine and the device clock, offline: conditions with ||,
# != and in on 16-bit registers, two layouts on one report ID, masked
# matches, store, storeRecord, or and andNot, memory, bitmap, prefix and
# status replies, bulk replies in read-sized chunks, the three overflow
# rules, GET_REPORT of the layout that would go out, a clock counter, no
# allocation per command or report, the Triton's IMU register, the clock's
# grid under each missed-tick rule with start, stop and restart, the idle
# repeat's period, condition and timestamps, and a repeat that sends the
# state as submitted while the consumer rewrites its dictionary.
function Scenario-Protocol-Engine {
    Invoke-Probe -Dir 'protocol_engine_check' -Exe 'ProtocolEngineCheck.exe' `
                 -Message 'the protocol engine or the device clock no longer behaves as its profile states (see probe stdout)'
}

# S96: catalog data and driver text against the captures and sources they
# come from. Every comment line of the two driver INFs is plain ASCII. The
# Xbox 360 profiles carry a real pad's manufacturer string. The flight
# stick and the PS Move carry their captured descriptors, equal to the
# dumps their notes cite, and the Move's input report puts each control
# where psmoveapi reads a real Move's, its motion on the axes RPCS3 reads
# and in the units of the calibration its feature answers serve. The
# descriptor HMDeviceExtractor rebuilds from the parsed form Windows keeps
# has the range of each array and the unused bits a report begins with, and
# Windows' own parser makes the same table of it as of the device's own, for
# every descriptor in the catalog and 4000 made-up ones.
# Offline. The INF part and the ControllersInfo dump read the source tree
# and its reference clones, and print [SKIP] without them.
function Scenario-Capture-Fidelity {
    Invoke-Probe -Dir 'capture_fidelity_check' -Exe 'CaptureFidelityCheck.exe' -Arguments '' `
                 -Message 'catalog data or driver text differs from the capture or source it comes from (see probe stdout)'
}

# S97: the Switch family's protocol mechanisms carry a second device, offline:
# joycon-l-proof, a Joy-Con (L) built from switch-pro's mechanisms, loads,
# answers SDL's Joy-Con open with nxbt's device info, and its 0x3F stick
# hat follows dekuNukem's grid in all eight directions.
function Scenario-Switch-Family {
    Invoke-Probe -Dir 'switch_family_check' -Exe 'SwitchFamilyCheck.exe' -Arguments '' `
                 -Message 'a Joy-Con built from the Switch Pro mechanisms no longer answers or reports as its sources state (see probe stdout)'
}

function Scenario-Arith-Roundtrip {
    Invoke-Probe -Dir 'arith_roundtrip_check' -Exe 'ArithRoundtripCheck.exe' -Arguments 'check' `
                 -Message 'a raw value a consumer reads from a device no longer returns through the SDK as that value (see probe stdout for the conversion)'
    # Every float in [0, 1] through each catalog conversion, against the
    # design note's table: a range a descriptor brings in, or a change of
    # arithmetic, that the table does not list fails here.
    Invoke-Probe -Dir 'arith_roundtrip_check' -Exe 'ArithRoundtripCheck.exe' -Arguments 'diff' -Tag 'diff' `
                 -Message 'a catalog conversion changes in a way the design note''s table does not list (see probe stdout for the conversion)'
}

# S92: profiles as data, the SDK side. profile_model_check loads the catalog
# and a user's directory strictly: every defect a file can carry is refused
# at its JSON path and listed in HMContext.ProfileLoadIssues, a report no
# program could receive is listed and its profile loads, a create and a
# build meet one exception type for a bad profile, and the catalog files of
# every earlier v1.x tag load but for the removed spellings. A feature
# answer's per-controller bytes come from its value sources and patches,
# each entry of an answer table matches by its own rule, the SDK writes
# its half of the version contract and the HID device's attributes a
# profile gives (hidPid, hidVersionNumber, hidProductString) reach the
# driver's values, the deploy floor is 2.0.0, the start waits hold a failed
# start while Windows installs or the device settles after one it refused,
# a USB/IP device a driver package binds as a composite fails its create
# with the package's name when its HID interface fails, a UMDF2 create
# waits out an install that restarts a later HID collection,
# FromProfile copies the whole profile, and HMProfile's maps, extended
# reports and layout read as copies a program can change without changing
# the profile. Offline.
function Scenario-Profile-Model {
    Invoke-Probe -Dir 'profile_model_check' -Exe 'ProfileModelCheck.exe' -Arguments 'check' `
                 -Message 'a profile loads, resolves or answers otherwise than the data-driven design states (see probe stdout for the check)'
}

# S93: the version contract on the live UMDF2 driver. A fresh-token
# controller's driver reads its index from the identity entry before its
# first start, for a plain HID device and an xinputhid pad, a device
# without report IDs answers its message after HID class's leading 0, each
# catalog profile with a model, read back by HMDeviceExtractor, names the
# model its identity gives it and, created on the same index, answers as
# the device did, the three profiles whose descriptors Windows refused
# start, and a create whose descriptor Windows refuses fails with problem
# code 10 and removes its device.
function Scenario-Contract-Live {
    Invoke-Probe -Dir 'contract_live_check' -Exe 'ContractLiveCheck.exe' -Arguments 'check' `
                 -Message 'the live driver does not hold the version contract or FeatureAnswers as the design states (see probe stdout for the check)'
}

# S98: the Switch Pro protocol responder (issues #33, #36 and #37). The
# probe opens the virtual pad over raw HID under the real Bluetooth
# descriptor and runs the init SDL3's HIDAPI_DriverSwitch runs over
# Bluetooth: device info, stick and IMU calibration, vibration and input
# mode. It then checks the 0x30 stream, the input and IMU round trip and
# the rumble decode, and that the USB-only 0x80 family answers nothing, as
# on a real Bluetooth pad.
function Scenario-Switch-Pro-Protocol {
    Invoke-Probe -Dir 'switch_pro_check' -Exe 'SwitchProCheck.exe' `
                 -Message 'the Switch Pro no longer answers SDL''s Bluetooth init, streams 0x30, carries input and IMU, or decodes rumble as a real pad does (see probe stdout)'
}

# S99: the Switch Pro before its handshake (issues #35 and #37). Under the
# real Bluetooth descriptor the idle stream is the 12-byte 0x3F simple-mode
# report, the one report DirectInput can parse, and the first 0x01
# subcommand switches the stream to the 49-byte 0x30.
function Scenario-Switch-Descriptor-Idle {
    Invoke-Probe -Dir 'switch_descriptor_idle_check' -Exe 'SwitchDescriptorIdleCheck.exe' `
                 -Message 'the Switch Pro''s idle 0x3F stream, or its switch to 0x30 on the first 0x01 subcommand, no longer matches a real pad (see probe stdout)'
}

# S100: the Switch Pro through real SDL3 (issue #33's acceptance line).
# HIDAPI_DriverSwitch opens the virtual pad, completes init, reads
# calibrated sticks and buttons, and reports gyro and accel through
# SDL_GetGamepadSensorData. The probe loads the unfiltered SDL3 build
# beside the repository, as the fork's head hides HIDMaestro pads by
# design, and prints [SKIP] where no SDL3 build is there.
function Scenario-Switch-Pro-Sdl3 {
    Invoke-Probe -Dir 'switch_pro_sdl3_check' -Exe 'SwitchProSdl3Check.exe' `
                 -Message 'SDL3''s HIDAPI_DriverSwitch no longer opens the virtual Switch Pro, completes its init, or reads its sticks, buttons and motion (see probe stdout)'
}

# S108: a Bluetooth profile presents its own form on every backend, and a
# program reads it on the Bluetooth bus. Offline: what each of the catalog's
# Bluetooth profiles presents on each backend, its USB device, the marker of
# its transport and the bus hidapi's rule reads from the node. Then, on each
# backend the machine runs, UMDF2 and USB/IP on x64 and USB/IP on ARM64:
# every Bluetooth profile but the Xbox pads is created and its node read as
# hidapi reads it, with its version, product string and reports, and SDL
# 3.4.18's release DLL for this architecture opens each Sony, Nintendo,
# Stadia and Luna pad and each one's USB profile. A Bluetooth pad must read
# as Bluetooth and wireless on both, and a USB one as USB and wired. The
# release is the official SDL3-3.4.18 zip beside the tree,
# SDL3-release-3.4.18 on x64 and SDL3-release-3.4.18-arm64 on ARM64. Last,
# two of each Bluetooth LE pad at once: hidapi must show each one's own
# address as its serial number, and its maker, from the moment its HID
# device arrives.
function Scenario-Bluetooth-Identity {
    $failed = @()
    try {
        Invoke-Probe -Dir 'bluetooth_identity_check' -Exe 'BluetoothIdentityCheck.exe' -Arguments 'offline' -Tag 'offline' `
                     -Message 'a Bluetooth profile no longer presents its own form, its USB device or the marker of its transport (see probe stdout)'
    } catch { $failed += $_.Exception.Message }
    $backends = if ((Get-MachineArch) -eq 'arm64' -or $env:HIDMAESTRO_BACKEND -eq 'usbip') { @('usbip') } else { @('umdf2', 'usbip') }
    $sdl = Join-Path (Split-Path $repoRoot) ('SDL3-release-3.4.18' + $(if ((Get-MachineArch) -eq 'arm64') { '-arm64' } else { '' }))
    foreach ($backend in $backends) {
        try {
            Invoke-Probe -Dir 'bluetooth_identity_check' -Exe 'BluetoothIdentityCheck.exe' -Arguments "live $backend" -Tag "live-$backend" `
                         -Message "a Bluetooth profile does not read as Bluetooth on $backend, or its version, product string or reports are not its own (see probe stdout)"
        } catch { $failed += $_.Exception.Message }
        try {
            Invoke-Probe -Dir 'bluetooth_identity_check' -Exe 'BluetoothIdentityCheck.exe' -Arguments "sdl $backend `"$sdl`"" -Tag "sdl-$backend" `
                         -Message "SDL 3.4.18 no longer opens, reads or drives a Bluetooth pad as a Bluetooth pad on $backend (see probe stdout)"
        } catch { $failed += $_.Exception.Message }
        try {
            Invoke-Probe -Dir 'bluetooth_identity_check' -Exe 'BluetoothIdentityCheck.exe' -Arguments "serial $backend `"$sdl\SDL3.dll`" amazon-luna-ble stadia-controller-bt xbox-series-xs-bt xbox-elite-v2-bt-v2" -Tag "serial-$backend" `
                         -Message "hidapi no longer reads a Bluetooth LE pad's address as its serial number, or its maker, on $backend (see probe stdout)"
        } catch { $failed += $_.Exception.Message }
    }
    if ($failed.Count -gt 0) { throw ($failed -join ' AND ') }
}

# S109: the ten Xbox 360 profiles on each backend the machine runs. Each is
# created, takes a slot, and reads its capabilities, its HID device and
# its product string. Where both backends run, XInputGetCapabilities, the
# XInput state of one input, XInputSetState's packet and the product
# string are the same on both, and UMDF2's HID device has the layout of
# the profile's descriptor. On USB/IP xusb22's HID device has that layout
# too, unless the profile's notes state the difference (R8). Exit 2 when
# another program that embeds HIDMaestro is running.
function Scenario-Xusb-Family {
    Invoke-Probe -Dir 'xusb_persona_check' -Exe 'XusbPersonaCheck.exe' -Arguments 'family' -Tag 'family' `
                 -Message 'an Xbox 360 profile reads differently on the two backends, or its HID device on USB/IP differs from its descriptor where its notes do not say so (see probe stdout)' -SkipCodes 2
}

# S110: the battery the pad behind the receiver reports, on the backend
# Auto resolves to: what xusb22 answers on USB/IP for the receiver's
# battery status, and the same from the companion on UMDF2.
function Scenario-Xusb-Battery-Receiver {
    Invoke-Probe -Dir 'xusb_battery_check' -Exe 'XusbBatteryCheck.exe' -Arguments '--profile xbox-360-wireless' -Tag 'receiver' `
                 -Message 'the pad behind the receiver no longer reports the battery its profile states (see probe stdout)' -SkipCodes 2
}

# S111: one WGI device for each of the ten Xbox 360 profiles, three fresh
# creates each: one RawGameController, and one Gamepad for a pad of the
# gamepad subtype, none for a wheel, stick, dance pad or guitar.
function Scenario-Xusb-Wgi-Family {
    $probe = Resolve-ProbeBinary 'xusb_wgi_single_check' 'XusbWgiSingleCheck.exe'
    $p = Start-Process -FilePath $probe -ArgumentList '--profiles family' -PassThru -NoNewWindow
    $null = $p.Handle
    Wait-Exit -Proc $p -What (Split-Path $probe -Leaf)
    if ($p.ExitCode -ne 0) {
        throw ("XusbWgiSingleCheck --profiles family exited " + $p.ExitCode + ": an Xbox 360 profile is not one WGI device, or its Gamepad count is not its subtype's (see probe stdout)")
    }
}

# S112: HMGamepadStateHelpers.StandardAxes keeps every stick's axes
# when a profile's layout declares no triggers (switch-pro-usb,
# dualshock-3, hori-horipad-switch, logitech-f310, logitech-f710). Offline
# every catalog profile with a stick, and since 2.4.4 what Sticks and
# Triggers call each control, where each axis rests over the catalog, which
# way the pedals and throttles count, and whole reports of real devices.
# Live the right stick and five of those reports in the HID report on the
# backend the run resolves to, then through SDL 3.4.18's release DLL for this architecture beside
# the tree, as S108 reads it.
function Scenario-Standard-Axes {
    $failed = @()
    foreach ($a in @('offline'), @('live', 'auto')) {
        try { Invoke-Probe -Dir 'standard_axes_check' -Exe 'StandardAxesCheck.exe' -Arguments ($a -join ' ') -Tag $a[0] `
                           -Message 'a stick lost its value to the trigger values, or a control has the wrong name, rest or direction (see probe stdout)' } catch { $failed += $_.Exception.Message }
    }
    $sdl = Join-Path (Split-Path $repoRoot) ('SDL3-release-3.4.18' + $(if ((Get-MachineArch) -eq 'arm64') { '-arm64' } else { '' }))
    try { Invoke-Probe -Dir 'standard_axes_check' -Exe 'StandardAxesCheck.exe' -Arguments "sdl auto `"$sdl`"" -Tag 'sdl' `
                       -Message 'SDL reads a right stick that StandardAxes filled elsewhere (see probe stdout)' } catch { $failed += $_.Exception.Message }
    if ($failed.Count -gt 0) { throw ($failed -join ' AND ') }
}

# S101: removing HIDMaestro, HIDMaestroUninstall.exe and HMUninstall. On
# every machine the tool's preview and the API's change nothing, read
# against a snapshot the probe takes without the SDK. On a machine without
# Windows Sandbox and with HIDMAESTRO_UNINSTALL_FIXTURE=1 (the Celeron), the
# real removal runs here, the machine must read clean, and the driver
# installs again with one controller created and disposed. Where Windows
# Sandbox exists, the real removal runs inside it, beside the scenarios after
# S73, since one sandbox runs at a time, and this slot collects it.
function Scenario-Uninstall {
    Invoke-Probe -Dir 'uninstall_check' -Exe 'UninstallCheck.exe' -Arguments 'preview' -Tag 'preview' `
                 -Message 'a preview of the removal changed the machine, or missed what HIDMaestro left (see probe stdout)'
    Invoke-Probe -Dir 'uninstall_check' -Exe 'UninstallCheck.exe' -Arguments 'fixture' -Tag 'fixture' -SkipCodes 2 -DeadlineSeconds 1800 `
                 -Message 'the removal on this machine left HIDMaestro behind, restarted a USB root hub, or the driver did not install again (see probe stdout)'
    $message = 'the removal in Windows Sandbox did not refuse beside a running program, left HIDMaestro behind, or broke a program that removed it in its own process (see probe stdout)'
    if ($script:S101Run) {
        $run = $script:S101Run
        $script:S101Run = $null
        Complete-BackgroundProbe -Run $run -Message $message -SkipCodes 2 -DeadlineSeconds 1800
    } else {
        Invoke-Probe -Dir 'uninstall_check' -Exe 'UninstallCheck.exe' -Arguments 'sandbox' -Tag 'sandbox' -Message $message -SkipCodes 2 -DeadlineSeconds 1800
    }
}

# S102: each of the SDK's long-running loops outlives a pass that fails and
# never spins on one that fails again and again, offline: the device clock on
# a tick or a Running that throws and a protocol host on a write that throws,
# the USB/IP input pump on a wait that fails at once and on a pass that
# throws, the wait for a frame's delivery on a handle that fails, the audio
# pump and audio event thread, the server's accept loop on a listener that
# stops listening, a connection that ends on the server's own exception, the
# VR haptic reader and the output reader. Each case runs in a child process.
# Eight of them spin a thread on one core for 2 s, the yardstick a loop's
# cycles are measured against.
function Scenario-Loop-Containment {
    Invoke-Probe -Dir 'loop_containment_check' -Exe 'LoopContainmentCheck.exe' -Arguments '' `
                 -Message 'an SDK loop spins on a pass that fails, ends on one, or does not log it (see probe stdout)'
}

# S103: the SInput personas (issue #75). Over raw HID, sinput answers
# SDL's features command with the issue's bytes and joypad-steam-input
# with joypad-os's, each decodes the host's haptics and decodes nothing
# for the commands its reference ignores, and raw frames written across
# a reply's delivery never replace it. Then the unfiltered SDL3 build of
# PadForge's fork beside the repository opens two sinput pads through its
# SInput driver, reads a frame, rumbles one pad, is refused a color, and
# writes no player LED or color. The probe prints [SKIP] for the SDL part
# where that build is not there.
function Scenario-Sinput-Persona {
    Invoke-Probe -Dir 'sinput_check' -Exe 'SinputCheck.exe' `
                 -Message 'an SInput persona no longer answers SDL''s features command as its reference does, decodes the host''s output wrongly, or does not open in SDL3''s SInput driver (see probe stdout)'
}

# S104: driver signing and backend resolution. The verdict on HIDMaestro's
# driver package against the probe's own read of the code integrity options
# and against the driver store, the decision over the options the test
# machines read, the backend Auto resolves to and the resolution of a create,
# and Windows' own answer for HIDMaestro's installed catalog and for a
# catalog signed as HIDMaestro signs. On a machine whose Windows refuses the
# package and that holds none, an explicit Umdf2 request throws
# HMDriverSigningException and writes nothing of the driver, and a program
# that names no backend installs the USB/IP host controller and creates a
# controller on it. That part is live and runs under the battery's bench
# lock. It prints [SKIP] where Windows installs HIDMaestro's driver, and
# runs on the ARM64 Surface.
function Scenario-Driver-Signing {
    Invoke-Probe -Dir 'driver_signing_check' -Exe 'DriverSigningCheck.exe' `
                 -Message 'the signing verdict disagrees with the machine, a create resolves to the wrong backend, a failed import is blamed on signing where Windows accepts the catalog, or a refused install changed the machine (see probe stdout)'
}

# S105: the Xbox 360 profiles on the USB/IP backend as XUSB functions, the
# USB devices Windows gives its inbox xusb22. Offline, each of the ten
# XUSB companion profiles presents its function from the XUSB model (a
# retail wired pad, or for xbox-360-wireless a retail 045E:0719 receiver
# with the pad on its first slot) with its VID, PID and the subtype the
# UMDF2 companion answers. Each function's input report reads in XInput as
# the companion's state does for 20,000 states, its output rules give the
# companion's packets, an identity xusb22.inf does not list by hardware ID
# serves the compatible ID XUSB10 (XUSB20 for a receiver), and the
# identities xinputhid.inf and dc1-controller.inf bind are refused at load,
# a receiver's xinput.information among them. A USB/IP client then plays
# the host for both functions: descriptors, strings, stalls, the receiver's
# announcement, link packet and battery status, its answers to connection
# requests, the input reports, and the rumble and LED requests as the
# companion's 5-byte XInput packets. Live, for
# xbox-360-wired and xbox-360-wireless on USB/IP: xusb22 binds the device,
# the create returns with the XInput slot taken, a submitted state reads
# back through XInputGetState, XInputSetState arrives as the companion's
# packet, a raw frame of another length is refused, a second pad takes a
# slot of its own, and dualsense-composite beside them reads back over HID
# as the positive control. Exit 2 when another program that embeds
# HIDMaestro is running.
function Scenario-Xusb-Persona {
    Invoke-Probe -Dir 'xusb_persona_check' -Exe 'XusbPersonaCheck.exe' `
                 -Message 'an Xbox 360 profile on USB/IP no longer presents its XUSB function, does not bind xusb22, or does not round-trip state and rumble through XInput as the companion does (see probe stdout)' -SkipCodes 2
}

# S113: the five Bluetooth Xbox pads, on the USB/IP backend and on the
# default driver, each as the HID device it is over Bluetooth with xinputhid
# on the device's node, as Windows installs it for a real pad. Offline: each
# form's descriptor, version and
# button, stick, trigger and hat positions against SDL's and xpadneo's
# parsers. Live: the device tree, XInput control by control, what XInput and
# Windows.Gaming.Input report the pad as, the rumble packet, a second create
# and a plain profile on the same record, whose name is left in neither the
# user's nor the machine's joy.cpl key of the IDs. One pad's re-plug between
# the two is held at each of its steps: a create waits out the start its
# device refused, and a device taken off meanwhile leaves the next
# controller's alone. Then the Xbox button of a pad that sends it in a
# report of its own, held through a moved stick and pressed fifty times.
# Umdf2, on x64: the same readings on the default driver, where both report
# the pads wireless too, with the Share bit, XInput's power-off request, what
# a dispose leaves, a second create on the same path and two pads at once.
# Exit 2 when another program that embeds HIDMaestro is running.
function Scenario-Bluetooth-Xbox-Hid {
    $failed = @()
    try {
        Invoke-Probe -Dir 'bluetooth_hid_check' -Exe 'BluetoothHidCheck.exe' -Arguments 'offline' -Tag 'offline' `
                     -Message 'a Bluetooth Xbox pad''s HID form, its node values or a load rule changed (see probe stdout)'
    } catch { $failed += $_.Exception.Message }
    try {
        Invoke-Probe -Dir 'bluetooth_hid_check' -Exe 'BluetoothHidCheck.exe' -Arguments 'live' -Tag 'live' -SkipCodes @(2) `
                     -Message 'a Bluetooth Xbox pad on USB/IP no longer starts with xinputhid on its node, or XInput or Windows.Gaming.Input read it wrong (see probe stdout)'
    } catch { $failed += $_.Exception.Message }
    try {
        Invoke-Probe -Dir 'bluetooth_hid_check' -Exe 'BluetoothHidCheck.exe' -Arguments 'hold xbox-one-s-bt' -Tag 'hold' -SkipCodes @(2) `
                     -Message 'the Xbox button of a pad that sends it in its own report does not stay down while held, or stays down after its release (see probe stdout)'
    } catch { $failed += $_.Exception.Message }
    try {
        Invoke-Probe -Dir 'bluetooth_hid_check' -Exe 'BluetoothHidCheck.exe' -Arguments 'guide xbox-one-s-bt 50' -Tag 'guide' -SkipCodes @(2) `
                     -Message 'XInput missed a press or a release of the Xbox button (see probe stdout)'
    } catch { $failed += $_.Exception.Message }
    if ((Get-MachineArch) -ne 'arm64') {
        try {
            Invoke-Probe -Dir 'bluetooth_hid_check' -Exe 'BluetoothHidCheck.exe' -Arguments 'umdf2' -Tag 'umdf2' -SkipCodes @(2) `
                         -Message 'a Bluetooth Xbox pad on the default driver does not read wireless, lost a control, or left something behind (see probe stdout)'
        } catch { $failed += $_.Exception.Message }
    }
    if ($failed.Count -gt 0) { throw ($failed -join ' AND ') }
}

# S114: what a create hands back stays as it is, on each backend the machine
# runs, UMDF2 and USB/IP on x64 and USB/IP on ARM64. One profile of each way
# a controller reaches Windows is created while another thread reads XInput
# as a running game does. From the create's return and for four seconds the
# devnodes under the device are the same ones and started, the handles
# opened on its HID collections at the return answer, a plain pad's read
# keeps delivering reports, and an XInput pad holds its slot on every read.
# On UMDF2 a last part forces the software companion's race: an xinputhid
# pad's ParentIdPrefix is written only once its HID child has arrived under
# a prefix of Windows' own and XInput holds it, and the create must still
# hand back a device whose child carries the identity's prefix and stays as
# it is. S73's part F runs the same check with each profile as its Windows'
# first game controller, the case where Windows restarts the collection at
# its install. Exit 2 when another program that embeds HIDMaestro is
# running.
function Scenario-Create-Stands {
    $failed = @()
    $backends = if ((Get-MachineArch) -eq 'arm64' -or $env:HIDMAESTRO_BACKEND -eq 'usbip') { @('usbip') } else { @('umdf2', 'usbip') }
    foreach ($backend in $backends) {
        try {
            Invoke-Probe -Dir 'first_create_check' -Exe 'FirstCreateCheck.exe' -Arguments "live $backend" -Tag "live-$backend" -SkipCodes @(2) `
                         -Message "a controller on $backend went away, restarted or lost its XInput slot after its create returned (see probe stdout)"
        } catch { $failed += $_.Exception.Message }
    }
    if ($failed.Count -gt 0) { throw ($failed -join ' AND ') }
}

# S106: the wired Xbox One S pad as a USB device on the USB/IP backend
# (xbox-one-s-full), which has no HID interface and speaks the Gaming Input
# Protocol. Offline, the profile's descriptor set is the device Microsoft's
# GIP specification describes, its metadata is Santroller's with the
# persona's own firmware version, and a mis-authored copy is refused at its
# mistake. A USB/IP client then plays the host: Hello every 500 ms until
# answered, the metadata in fragments paced by the host's acknowledgements,
# Start, Status and the first input report, Guide and Share, and the Direct
# Motor command on the output ring in the UMDF2 form's shape. Live, Windows'
# inbox dc1-controller and xboxgip bind the device, xboxgip holds the
# metadata it served, a submitted state reads back through XInputGetState,
# Share reads in the XUSB gamepad state, XInputSetState arrives as the Direct
# Motor command, GameInput's trigger levels are recorded, Windows.Gaming.Input
# lists the pad once, and dualsense-composite beside it reads back over HID
# as the positive control. Exit 2 when another program that embeds
# HIDMaestro is running.
#
# The family part creates each xinputhid profile as its GIP form and reads
# it through XInput, WGI and the HID child's haptics output report.
function Scenario-Gip-Persona {
    Invoke-Probe -Dir 'gip_persona_check' -Exe 'GipPersonaCheck.exe' `
                 -Message 'the wired Xbox One S pad on USB/IP no longer presents the device the GIP specification describes, does not bind Windows'' GIP driver, or does not round-trip state and rumble through XInput (see probe stdout)' -SkipCodes 2
    Invoke-Probe -Dir 'gip_persona_check' -Exe 'GipPersonaCheck.exe' -Arguments 'family' -Tag 'family' `
                 -Message 'an xinputhid profile no longer presents its GIP form, or reads differently through XInput, WGI or its haptics output report (see probe stdout)' -SkipCodes 2
}

# S107: the same profile on both backends. parity creates every deployable
# profile both backends present on each backend this machine runs (both on
# x64, USB/IP on a machine that refuses HIDMaestro's driver), each started
# with no problem code, and where both run, the HID class reads the same
# attributes, button and value caps of every report type and product
# string on each, and an output report written to the device reaches the
# program as the same packet. A Bluetooth pad whose own descriptor declares
# a collection its UMDF2 form's does not, the Elite Series 2's keyboard,
# shows it on USB/IP beside the ones both share, which read the same. long
# reads reports over 64 bytes whole on USB/IP, at the derived speed and
# pinned to full speed. ports fills the
# host controller's USB 2.0 ports: the create past the last is refused by
# name and the rest keep working. start opens each derived device's HID
# interface the moment its create returns. oem gives the identity's
# joy.cpl name while a USB/IP controller lives and puts the value before
# it back after. identity keeps one key's HID interface path across a
# dispose and a process restart. twoprograms: two programs on one host
# controller hold their own bus locations, and one's dispose leaves the
# other's device. Exit 2 when another program that embeds HIDMaestro runs.
function Scenario-Backend-Parity {
    $msg = 'a profile presents differently on the two backends, or the USB/IP backend refuses, loses or misplaces a device (see probe stdout)'
    foreach ($part in @('parity', 'long', 'ports', 'start', 'late', 'oem', 'identity first', 'identity second', 'twoprograms', 'killedattach')) {
        Write-Host ('    part ' + $part)
        Invoke-Probe -Dir 'backend_parity_check' -Exe 'BackendParityCheck.exe' -Arguments $part `
                     -Tag ($part -replace ' ', '_') -Message $msg -SkipCodes 2
    }
}

# S115: what the programs that name a controller read for every deployable
# profile, on each backend the machine runs, UMDF2 and USB/IP on x64 and
# USB/IP on ARM64, against identity-pins.txt: the HID class with the bus
# hidapi's rule reads, XInput, Windows.Gaming.Input, SDL 3.4.18 with its
# default hints, and the id Chrome builds, computed with Chromium's own rules
# and tables. Each HID device gives the profile's manufacturer string, or
# none where Windows' own driver of the real device gives none, and on UMDF2
# the strings by index. On UMDF2 the HID device of a profile without a
# hidDeviceDescription keeps the name Windows gives it, a name written there
# as releases before 2.4.4 wrote it goes at the next naming pass, and a
# friendly name of another program's stays. GameInput lists pads of
# different kinds, a wheel, the Xbox 360 pads and the wired Xbox One and
# Series pads once each under their own IDs and revision, an Xbox pad with
# its own family and motors, in a program that listened before the device
# came and in one that starts after it (GameInputIds.cs). A Windows without
# GameInput leaves that part out with a note. A pinned line holds for both
# backends unless it names one, and on every Windows unless it names the
# build it holds from. A line that names either follows a comment that says
# why. A profile whose device a driver package from outside Windows and
# HIDMaestro drives on the machine is named and not compared. Offline: the pins cover every deployable
# profile, no reader is pinned to another device's IDs without a reason,
# the USB/IP pins read what the real devices on record read
# (real-devices.txt), and every profile whose IDs and connection an inbox
# INF of the machine names (xinputhid.inf, dc1-controller.inf, xusb22.inf)
# carries that INF's name for the device node as its deviceDescription. An
# ID the machine's INF does not name is not checked, by design. The SDL
# release is the official SDL3-3.4.18 zip beside the tree, as S108 loads it.
# Exit 2 when another program that embeds HIDMaestro is running.
function Scenario-Identity-Fidelity {
    $failed = @()
    try {
        Invoke-Probe -Dir 'identity_fidelity_check' -Exe 'IdentityFidelityCheck.exe' -Arguments 'offline' -Tag 'offline' `
                     -Message 'the identity pins no longer cover every deployable profile, a line that names a backend or a Windows build carries no reason, a reader is pinned to another device''s IDs without one, the USB/IP pins differ from a real device''s reading, or a profile''s deviceDescription is not the name an inbox INF gives its device node (see probe stdout)'
    } catch { $failed += $_.Exception.Message }
    $backends = if ((Get-MachineArch) -eq 'arm64' -or $env:HIDMAESTRO_BACKEND -eq 'usbip') { @('usbip') } else { @('umdf2', 'usbip') }
    $sdl = Join-Path (Split-Path $repoRoot) ('SDL3-release-3.4.18' + $(if ((Get-MachineArch) -eq 'arm64') { '-arm64' } else { '' }))
    foreach ($backend in $backends) {
        try {
            Invoke-Probe -Dir 'identity_fidelity_check' -Exe 'IdentityFidelityCheck.exe' -Arguments "live $backend `"$sdl`"" -Tag "live-$backend" -SkipCodes @(2) `
                         -Message "a profile on $backend no longer reads to the HID class, XInput, Windows.Gaming.Input, SDL or Chrome as its pins say, gives another manufacturer string, or is not one device under its own IDs to GameInput (see probe stdout)"
        } catch { $failed += $_.Exception.Message }
    }
    if ($failed.Count -gt 0) { throw ($failed -join ' AND ') }
}

# 2.4.0: touchscreens, touchpads and pens (digitizer_check). Offline: the
# packer over real descriptors read by the probe's own walk, the SDK's three
# starters and their answers, and the release slots. Live, on each backend:
# Windows' Device Mode and Input Mode writes, contacts and pen states read
# back through HidP, a 116-byte report and the 1024-byte lane limit. Kill:
# the release of contacts a killed consumer left down. A desktop someone is
# signed in to and using gets contacts in range only, no tip and no click.
function Scenario-Digitizer {
    $failed = @()
    try {
        Invoke-Probe -Dir 'digitizer_check' -Exe 'DigitizerCheck.exe' -Arguments 'offline' -Tag 'offline' `
                     -Message 'the touch or pen packer no longer packs a real descriptor as the probe reads it, a starter lost a field or an answer, or the release slots took part of a report (see probe stdout)'
    } catch { $failed += $_.Exception.Message }
    # With no one signed in, query user writes "No User exists for *" to
    # stderr and exits 1, which the script's 'Stop' preference turns into a
    # terminating error in Windows PowerShell 5.1. Nobody signed in means no
    # console in use.
    $inUse = $false
    $eap = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $inUse = [bool](query user 2>$null | Select-String -Pattern 'console\s+\d+\s+Active')
    } finally { $ErrorActionPreference = $eap }
    $hover = if ($inUse) { ' hover' } else { '' }
    if ($inUse) { Write-Host '    a console session is active: contacts in range only' }
    $backends = if ((Get-MachineArch) -eq 'arm64' -or $env:HIDMAESTRO_BACKEND -eq 'usbip') { @('usbip') } else { @('umdf2', 'usbip') }
    foreach ($backend in $backends) {
        try {
            Invoke-Probe -Dir 'digitizer_check' -Exe 'DigitizerCheck.exe' -Arguments "live $backend$hover" -Tag "live-$backend" -SkipCodes @(2) `
                         -Message "a touchscreen, touchpad or pen on $backend no longer reaches Windows as one, or its reports no longer read back whole (see probe stdout)"
        } catch { $failed += $_.Exception.Message }
        try {
            Invoke-Probe -Dir 'digitizer_check' -Exe 'DigitizerCheck.exe' -Arguments "kill $backend$hover" -Tag "kill-$backend" -SkipCodes @(2) `
                         -Message "contacts a killed consumer left down on $backend are no longer released whole, or its device stays (see probe stdout)"
        } catch { $failed += $_.Exception.Message }
    }
    if ($failed.Count -gt 0) { throw ($failed -join ' AND ') }
}

# DirectInput force feedback as a game plays it (ffb_game_check). Offline:
# the numbers, a full pool, a reset, the pool and the state of a USB/IP
# device over a socket, then the live run's checks against recorded lines
# with one fault at a time. Live, on each backend: a 64-bit and a 32-bit
# game on a joystick and on a gamepad, every report compared, and a
# Windows.Gaming.Input program. Both learn from the state the program
# publishes that an effect has ended.
function Scenario-Ffb-Game {
    $failed = @()
    try {
        Invoke-Probe -Dir 'ffb_game_check' -Exe 'FfbGameCheck.exe' -Arguments 'offline' -Tag 'offline' `
                     -Message 'a USB/IP device no longer numbers effects, frees them or answers its pool and state as DirectInput needs, or a check of the live run lets a fault through (see probe stdout)'
    } catch { $failed += $_.Exception.Message }
    $backends = if ((Get-MachineArch) -eq 'arm64' -or $env:HIDMAESTRO_BACKEND -eq 'usbip') { @('usbip') } else { @('umdf2', 'usbip') }
    foreach ($backend in $backends) {
        try {
            Invoke-Probe -Dir 'ffb_game_check' -Exe 'FfbGameCheck.exe' -Arguments "live $backend" -Tag "live-$backend" -SkipCodes @(2) `
                         -Message "a game's forces on $backend no longer arrive whole and under their effects' numbers, or it no longer learns that one has ended (see probe stdout)"
        } catch { $failed += $_.Exception.Message }
    }
    if ($failed.Count -gt 0) { throw ($failed -join ' AND ') }
}

# ====================================================================
#  Runner
# ====================================================================

$scenarios = @(
    @{ Name = 'S01_Single_360_BT_360';            Body = ${function:Scenario-Single-360-BT-360} },
    @{ Name = 'S02_Single_360_BT_360_BT';         Body = ${function:Scenario-Single-360-BT-360-BT} },
    @{ Name = 'S03_Single_LongCycle_8swaps';      Body = ${function:Scenario-Single-LongCycle} },
    @{ Name = 'S04_Single_BT_360_BT';             Body = ${function:Scenario-Single-BT-360-BT} },
    @{ Name = 'S05_Single_Mixed_Families';        Body = ${function:Scenario-Single-Mixed-Families} },
    @{ Name = 'S06_Single_SameProfileSwap';       Body = ${function:Scenario-Single-SameProfileSwap} },
    @{ Name = 'S07_Multi_CreateAll_Idle';         Body = ${function:Scenario-Multi-CreateAll-Idle} },
    @{ Name = 'S08_Multi_SwapOneSlot';            Body = ${function:Scenario-Multi-SwapOneSlot} },
    @{ Name = 'S09_Multi_SwapAllSlots';           Body = ${function:Scenario-Multi-SwapAllSlots} },
    @{ Name = 'S10_Multi_RemoveOne';              Body = ${function:Scenario-Multi-RemoveOne} },
    @{ Name = 'S11_Multi_MultipleXinputhid';      Body = ${function:Scenario-Multi-MultipleXinputhid} },
    @{ Name = 'S12_ForceKill_Recovery';           Body = ${function:Scenario-ForceKill-Recovery} },
    @{ Name = 'S13_AcrossProcess_Recreation';     Body = ${function:Scenario-AcrossProcess-Recreation} },
    @{ Name = 'S14_Single_RapidSwaps_NoSettle';   Body = ${function:Scenario-RapidSwaps-NoSettle} },
    @{ Name = 'S15_Multi_SixControllers';         Body = ${function:Scenario-Multi-SixControllers} },
    @{ Name = 'S16_Single_SameVidPid';            Body = ${function:Scenario-Single-SameVidPid} },
    @{ Name = 'S17_ForceKill_MidCascade';         Body = ${function:Scenario-ForceKill-MidCascade} },
    @{ Name = 'S18_Single_AlternatingPattern';    Body = ${function:Scenario-Single-AlternatingPattern} },
    @{ Name = 'S19_Multi_RapidMultiSlotSwap';     Body = ${function:Scenario-Multi-RapidMultiSlotSwap} },
    @{ Name = 'S20_Multi_HeterogeneousCascade';   Body = ${function:Scenario-Multi-HeterogeneousCascade} },
    @{ Name = 'S21_Custom_CreateIdle';            Body = ${function:Scenario-Custom-CreateIdle} },
    @{ Name = 'S22_Custom_SwapCycle';             Body = ${function:Scenario-Custom-SwapCycle} },
    @{ Name = 'S23_Multi_CustomInMix';            Body = ${function:Scenario-Multi-CustomInMix} },
    @{ Name = 'S24_PidFfb_RoundTrip';             Body = ${function:Scenario-PidFfb-RoundTrip} },
    @{ Name = 'S25_PidFfb_AllocFree';             Body = ${function:Scenario-PidFfb-AllocFree} },
    @{ Name = 'S26_PidFfb_FfbTest';               Body = ${function:Scenario-PidFfb-FfbTest} },
    @{ Name = 'S27_Xbox360_Dpad_XInput';          Body = ${function:Scenario-Xbox360-Dpad-XInput} },
    @{ Name = 'S28_Hat_Resolution_Encoder';       Body = ${function:Scenario-Hat-Resolution-Check} },
    @{ Name = 'S29_Sony_BT_Report31_Encoder';     Body = ${function:Scenario-Sony-BT-Report31-Check} },
    @{ Name = 'S30_Sony_BT_Output_RoundTrip';     Body = ${function:Scenario-Sony-BT-Output-Decode-Check} },
    @{ Name = 'S31_Sony_Data_Driven_Coverage';    Body = ${function:Scenario-Sony-Data-Driven-Coverage} },
    @{ Name = 'S32_V135_Features_Check';          Body = ${function:Scenario-V135-Features-Check} },
    @{ Name = 'S33_Trigger_Classifier_Check';     Body = ${function:Scenario-Trigger-Classifier-Check} },
    @{ Name = 'S34_Trigger_Live_Check';           Body = ${function:Scenario-Trigger-Live-Check} },
    @{ Name = 'S35_Sidewinder_Ffb_Check';         Body = ${function:Scenario-Sidewinder-Ffb-Check} },
    @{ Name = 'S36_Axis_Addressing_Check';        Body = ${function:Scenario-Axis-Addressing-Check} },
    @{ Name = 'S37_Layout_Audit_Check';           Body = ${function:Scenario-Layout-Audit-Check} },
    @{ Name = 'S38_Sony_BT_Axis_Role_Check';      Body = ${function:Scenario-Sony-BT-Axis-Role-Check} },
    @{ Name = 'S39_Foreign_Devnode_Survival';     Body = ${function:Scenario-Foreign-Devnode-Survival-Check} },
    @{ Name = 'S40_Xbox_Combined_Trigger';        Body = ${function:Scenario-Xbox-Combined-Trigger-Check} },
    @{ Name = 'S41_Xbox_Gip_Trigger_Resolver';    Body = ${function:Scenario-Xbox-Gip-Trigger-Resolver-Check} },
    @{ Name = 'S42_Usb_Composite_Schema';         Body = ${function:Scenario-Usb-Composite-Schema} },
    @{ Name = 'S43_Usbip_Server_Protocol';        Body = ${function:Scenario-Usbip-Server-Protocol} },
    @{ Name = 'S44_Usbip_Bundle_Deploy';          Body = ${function:Scenario-Usbip-Bundle-Deploy} },
    @{ Name = 'S45_Usbip_E2E_Composite';          Body = ${function:Scenario-Usbip-E2E-Composite} },
    @{ Name = 'S46_Sony_Feature_Gate';            Body = ${function:Scenario-Sony-Feature-Gate} },
    @{ Name = 'S47_Switch2_Pro_Profile';          Body = ${function:Scenario-Switch2-Pro} },
    @{ Name = 'S48_Switch2_Pro_Sdl3';             Body = ${function:Scenario-Switch2-Pro-Sdl3} },
    @{ Name = 'S49_Sony_Extra_Buttons';           Body = ${function:Scenario-Sony-Extra-Buttons} },
    @{ Name = 'S50_Vr_Controller_Smoke';          Body = ${function:Scenario-Vr-Controller-Smoke} },
    @{ Name = 'S51_Valve_Personas';               Body = ${function:Scenario-Valve-Personas} },
    @{ Name = 'S52_Valve_Wire';                   Body = ${function:Scenario-Valve-Wire} },
    @{ Name = 'S53_Valve_Sdl';                    Body = ${function:Scenario-Valve-Sdl} },
    @{ Name = 'S54_Valve_Steam';                  Body = ${function:Scenario-Valve-Steam} },
    @{ Name = 'S55_Valve_Multi';                  Body = ${function:Scenario-Valve-Multi} },
    @{ Name = 'S56_Valve_Raw_Path';               Body = ${function:Scenario-Valve-Raw-Path} },
    @{ Name = 'S57_Xusb_Wgi_Single';              Body = ${function:Scenario-Xusb-Wgi-Single} },
    @{ Name = 'S58_Identity_Derivation';         Body = ${function:Scenario-Identity-Derivation} },
    @{ Name = 'S59_Identity_Battery';            Body = ${function:Scenario-Identity-Battery} },
    @{ Name = 'S60_Xusb_Battery';                Body = ${function:Scenario-Xusb-Battery} },
    @{ Name = 'S61_Driver_Catalog';              Body = ${function:Scenario-Driver-Catalog} },
    @{ Name = 'S62_Valve_Firmware';              Body = ${function:Scenario-Valve-Firmware} },
    @{ Name = 'S63_Ds4_Report';                  Body = ${function:Scenario-Ds4-Report} },
    @{ Name = 'S64_Ds3_Sixaxis';                 Body = ${function:Scenario-Ds3-Sixaxis} },
    @{ Name = 'S65_Switch2_Composite';           Body = ${function:Scenario-Switch2-Composite} },
    @{ Name = 'S66_Registry_Ownership';          Body = ${function:Scenario-Registry-Ownership} },
    @{ Name = 'S67_Wgi_Mapping';                 Body = ${function:Scenario-Wgi-Mapping} },
    @{ Name = 'S68_Vr_Driver_Conflict';          Body = ${function:Scenario-Vr-Driver-Conflict} },
    @{ Name = 'S69_Kbm_Descriptors';             Body = ${function:Scenario-Kbm-Descriptors} },
    @{ Name = 'S70_Kbm_Raw_Input';               Body = ${function:Scenario-Kbm-Raw-Input} },
    @{ Name = 'S71_Coexistence';                 Body = ${function:Scenario-Coexistence} },
    @{ Name = 'S72_Protected_Staging';           Body = ${function:Scenario-Protected-Staging} },
    @{ Name = 'S73_Usbip_Clean_Install';         Body = ${function:Scenario-Usbip-Clean-Install} },
    @{ Name = 'S74_NativeAot_Smoke';             Body = ${function:Scenario-NativeAot-Smoke} },
    @{ Name = 'S75_SingleFile_Smoke';            Body = ${function:Scenario-SingleFile-Smoke} },
    @{ Name = 'S76_Json_Parity';                 Body = ${function:Scenario-Json-Parity} },
    @{ Name = 'S77_Pnp_Notify';                  Body = ${function:Scenario-Pnp-Notify} },
    @{ Name = 'S78_Build_Info';                  Body = ${function:Scenario-Build-Info} },
    @{ Name = 'S79_GameCube_Descriptors';        Body = ${function:Scenario-GameCube-Descriptors} },
    @{ Name = 'S80_GameCube_Protocol';           Body = ${function:Scenario-GameCube-Protocol} },
    @{ Name = 'S81_GameCube_WinUsb';             Body = ${function:Scenario-GameCube-WinUsb} },
    @{ Name = 'S82_GameCube_Dolphin';            Body = ${function:Scenario-GameCube-Dolphin} },
    @{ Name = 'S83_GameCube_Sdl';                Body = ${function:Scenario-GameCube-Sdl} },
    @{ Name = 'S84_Perf_Budget';                 Body = ${function:Scenario-Perf-Budget} },
    @{ Name = 'S85_Handler_Isolation';           Body = ${function:Scenario-Handler-Isolation} },
    @{ Name = 'S87_Interop_Decl';                Body = ${function:Scenario-Interop-Decl} },
    @{ Name = 'S88_Device_Shortcut';             Body = ${function:Scenario-Device-Shortcut} },
    @{ Name = 'S89_Device_Oracle';               Body = ${function:Scenario-Device-Oracle} },
    @{ Name = 'S90_Arith_Roundtrip';             Body = ${function:Scenario-Arith-Roundtrip} },
    @{ Name = 'S91_Vendor_Blob_Golden';          Body = ${function:Scenario-Vendor-Blob-Golden} },
    @{ Name = 'S94_Program_Equivalence';         Body = ${function:Scenario-Program-Equivalence} },
    @{ Name = 'S95_Protocol_Engine';             Body = ${function:Scenario-Protocol-Engine} },
    @{ Name = 'S96_Capture_Fidelity';            Body = ${function:Scenario-Capture-Fidelity} },
    @{ Name = 'S97_Switch_Family';               Body = ${function:Scenario-Switch-Family} },
    @{ Name = 'S92_Profile_Model';               Body = ${function:Scenario-Profile-Model} },
    @{ Name = 'S93_Contract_Live';               Body = ${function:Scenario-Contract-Live} },
    @{ Name = 'S98_Switch_Pro_Protocol';         Body = ${function:Scenario-Switch-Pro-Protocol} },
    @{ Name = 'S99_Switch_Descriptor_Idle';      Body = ${function:Scenario-Switch-Descriptor-Idle} },
    @{ Name = 'S100_Switch_Pro_Sdl3';            Body = ${function:Scenario-Switch-Pro-Sdl3} },
    @{ Name = 'S101_Uninstall';                  Body = ${function:Scenario-Uninstall} },
    @{ Name = 'S102_Loop_Containment';           Body = ${function:Scenario-Loop-Containment} },
    @{ Name = 'S103_Sinput_Persona';             Body = ${function:Scenario-Sinput-Persona} },
    @{ Name = 'S104_Driver_Signing';             Body = ${function:Scenario-Driver-Signing} },
    @{ Name = 'S105_Xusb_Persona';               Body = ${function:Scenario-Xusb-Persona} },
    @{ Name = 'S106_Gip_Persona';                Body = ${function:Scenario-Gip-Persona} },
    @{ Name = 'S107_Backend_Parity';             Body = ${function:Scenario-Backend-Parity} },
    @{ Name = 'S108_Bluetooth_Identity';         Body = ${function:Scenario-Bluetooth-Identity} },
    @{ Name = 'S109_Xusb_Family';                Body = ${function:Scenario-Xusb-Family} },
    @{ Name = 'S110_Xusb_Battery_Receiver';      Body = ${function:Scenario-Xusb-Battery-Receiver} },
    @{ Name = 'S111_Xusb_Wgi_Family';            Body = ${function:Scenario-Xusb-Wgi-Family} },
    @{ Name = 'S112_Standard_Axes';              Body = ${function:Scenario-Standard-Axes} },
    @{ Name = 'S113_Bluetooth_Xbox_Hid';         Body = ${function:Scenario-Bluetooth-Xbox-Hid} },
    @{ Name = 'S114_Create_Stands';              Body = ${function:Scenario-Create-Stands} },
    @{ Name = 'S115_Identity_Fidelity';          Body = ${function:Scenario-Identity-Fidelity} },
    @{ Name = 'S116_Digitizer';                  Body = ${function:Scenario-Digitizer} },
    @{ Name = 'S117_Ffb_Game';                   Body = ${function:Scenario-Ffb-Game} }
)

# What this machine has that a scenario part cannot be given by staging
# files, each read the way the part's probe reads it. A part that needs one
# the machine lacks does not qualify here: the battery lists it before the
# first scenario, and only then does its skip line pass (Assert-ProbeSkips).
function Get-MachineFacts {
    $facts = @{}
    # usbip_install_check and uninstall_check find wsb.exe on PATH.
    $facts.NoSandbox = -not (Get-Command wsb.exe -ErrorAction SilentlyContinue)
    # Raw Input lists no device in session 0, where a battery started over
    # SSH runs, and session 0 has no display for SteamVR's compositor, no
    # explorer.exe to take a user's token from, and no WGI reading of a pad
    # Windows' xusb22 drives.
    $facts.Session0 = ((Get-Process -Id $PID).SessionId -eq 0)
    # valve_steam_check and switch2_composite_check: steam.exe in either
    # Program Files folder.
    $facts.NoSteam = (@('C:\Program Files (x86)\Steam', 'C:\Program Files\Steam' | Where-Object { Test-Path -LiteralPath (Join-Path $_ 'steam.exe') }).Count -eq 0)
    # valve_firmware_check: hardwareupdater.exe beside the file the 2026
    # Steam Controller's steamUpdater value source names, under the first of
    # its roots that exists (ValueSources.Locate).
    $roots = New-Object System.Collections.Generic.List[string]
    foreach ($r in @(@('HKCU:\Software\Valve\Steam', 'SteamPath'), @('HKLM:\SOFTWARE\WOW6432Node\Valve\Steam', 'InstallPath'))) {
        try {
            $v = (Get-ItemProperty -LiteralPath $r[0] -Name $r[1] -ErrorAction Stop).($r[1])
            if ($v -is [string] -and $v.Trim()) { $roots.Add([IO.Path]::GetFullPath($v)) }
        } catch {}
    }
    $roots.Add((Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Steam'))
    $root = $roots | Where-Object { Test-Path -LiteralPath $_ -PathType Container } | Select-Object -First 1
    $facts.NoSteamUpdater = -not ($root -and (Test-Path -LiteralPath (Join-Path $root 'bin\hardwareupdater\hardwareupdater.exe')))
    # HMVR.SteamVRPath (VrDriverBuilder.FindSteamVR): the first of these
    # folders that holds bin\win64\vrpathreg.exe.
    $vr = New-Object System.Collections.Generic.List[string]
    foreach ($r in @(@('HKLM:\SOFTWARE\HIDMaestro', 'SteamVRPath', ''),
                      @('HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 250820', 'InstallLocation', ''),
                      @('HKLM:\SOFTWARE\WOW6432Node\Valve\Steam', 'InstallPath', 'steamapps\common\SteamVR'))) {
        try {
            $v = (Get-ItemProperty -LiteralPath $r[0] -Name $r[1] -ErrorAction Stop).($r[1])
            if ($v -is [string] -and $v) { $vr.Add($(if ($r[2]) { Join-Path $v $r[2] } else { $v })) }
        } catch {}
    }
    $vr.Add('C:\SteamVR')
    $facts.NoSteamVR = -not ($vr | Where-Object { Test-Path -LiteralPath (Join-Path $_ 'bin\win64\vrpathreg.exe') })
    # Windows on ARM64 refuses HIDMaestro's driver package, and HIDMaestro
    # makes its signing certificate with that package.
    $facts.Arm64 = ((Get-MachineArch) -eq 'arm64')
    return $facts
}

# The parts each fact takes out, for the list before the first scenario.
$script:NotQualifyingParts = [ordered]@{
    NoSandbox      = 'Windows Sandbox is not on this machine: S73, and the sandbox part of S101'
    NoSteam        = 'the Steam client is not on this machine: S54, and the Steam part of S65'
    NoSteamUpdater = "Steam's hardware updater is not on this machine: S62"
    NoSteamVR      = 'SteamVR is not on this machine: phase 2 of S50, and parts I11 and OF7 of S72'
    Session0       = "this battery runs in session 0: S37's Raw Input checks, S50's legacy reader app, S67's WGI readings of the XUSB pad, S70's Raw Input checks, and sections C and Y of S71"
    Arm64          = "Windows on ARM64 refuses HIDMaestro's driver package, with which its signing certificate is made: the signing parts of S61"
}

# What the selected scenarios need that can be staged or set, read the
# same way. The battery starts no scenario while one is missing.
function Get-MissingPrerequisites {
    param([hashtable]$Facts)
    $selected = @($scenarios | Where-Object { $_.Name -like $Filter } | ForEach-Object { $_.Name })
    function Wants([string[]]$Patterns) {
        foreach ($p in $Patterns) { if (@($selected | Where-Object { $_ -like $p }).Count -gt 0) { return $true } }
        return $false
    }
    $missing = New-Object System.Collections.Generic.List[string]
    $parent = if ($repoRoot) { Split-Path $repoRoot } else { $null }

    # A Windows Sandbox server already running, as an unelevated wsb call
    # leaves one, makes every elevated sandbox start fail.
    if ((Wants 'S73_*', 'S101_*') -and -not $Facts.NoSandbox) {
        foreach ($p in @(Get-Process WindowsSandboxServer -ErrorAction SilentlyContinue)) {
            $missing.Add(('no Windows Sandbox server running: WindowsSandboxServer ({0}) runs, and every elevated sandbox start fails beside an unelevated one: S73, S101' -f $p.Id))
        }
    }

    # A running Steam client opens every virtual Steam controller and writes
    # settings of its own. On the 2026 one they turn off the motion S53 reads
    # through SDL. The scenarios that need the client start it themselves.
    if (Wants 'S53_*') {
        foreach ($p in @(Get-Process steam -ErrorAction SilentlyContinue)) {
            $missing.Add(('no Steam client running: steam ({0}) runs, and a running client turns off the motion S53 reads' -f $p.Id))
        }
    }

    # Where Windows Sandbox is not, S101's removal runs as its fixture part,
    # which removes HIDMaestro for real and installs it again, only when
    # asked to.
    if ((Wants 'S101_*') -and $Facts.NoSandbox -and $env:HIDMAESTRO_UNINSTALL_FIXTURE -ne '1') {
        $missing.Add('HIDMAESTRO_UNINSTALL_FIXTURE=1, since this machine has no Windows Sandbox and the fixture part of S101 runs the removal here')
    }

    # driver_catalog_check signs with AuthenticodeSigner.SelectCertificate:
    # a certificate in LocalMachine\My whose subject is exactly
    # CN=HIDMaestroTestCert, with its private key, valid now, that allows
    # code signing (no enhanced key usage, or one that names it). HIDMaestro
    # makes it when its driver package installs, which Windows on ARM64
    # refuses.
    if ((Wants 'S61_*') -and -not $Facts.Arm64) {
        $now = Get-Date
        $cert = @(Get-ChildItem Cert:\LocalMachine\My -ErrorAction SilentlyContinue | Where-Object {
            $eku = @($_.Extensions | Where-Object { $_ -is [System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension] } | Select-Object -First 1)
            $_.Subject -ceq 'CN=HIDMaestroTestCert' -and $_.HasPrivateKey -and $_.NotBefore -le $now -and $now -le $_.NotAfter -and
                ($eku.Count -eq 0 -or @($eku[0].EnhancedKeyUsages | Where-Object { $_.Value -eq '1.3.6.1.5.5.7.3.3' }).Count -gt 0)
        })
        if ($cert.Count -eq 0) {
            $missing.Add("HIDMaestro's signing certificate (CN=HIDMaestroTestCert with its private key in LocalMachine\My), made when its driver package installs: the signing parts of S61")
        }
    }

    # The SDL builds beside the repository, where each probe looks.
    if ($parent) {
        $sdl = Join-Path $parent 'SDL3-build'
        $release = Join-Path $parent ('SDL3-release-3.4.18' + $(if ($Facts.Arm64) { '-arm64' } else { '' }))
        # AnyOf: one of the paths is enough. AllOf: every path must be there.
        $needs = @(
            @{ Want = @('S48_*', 'S100_*'); AnyOf = @((Join-Path $sdl 'SDL3.dll'), (Join-Path $sdl 'build\Release\SDL3.dll')); AllOf = @()
               What = 'SDL3-build\SDL3.dll or SDL3-build\build\Release\SDL3.dll: S48, S100' }
            @{ Want = @('S53_*', 'S55_*', 'S63_*', 'S64_*'); AnyOf = @(); AllOf = @((Join-Path $sdl 'build-stock\Release\SDL3.dll'))
               What = 'SDL3-build\build-stock\Release\SDL3.dll: S53, S55, S63, S64' }
            @{ Want = @('S65_*'); AnyOf = @(); AllOf = @((Join-Path $sdl 'build-unfiltered\Release\SDL3.dll'), (Join-Path $sdl 'build-unfiltered\Release\libusb-1.0.dll'))
               What = 'SDL3-build\build-unfiltered\Release with SDL3.dll and libusb-1.0.dll: S65' }
            @{ Want = @('S103_*'); AnyOf = @(); AllOf = @((Join-Path $sdl 'build-unfiltered-91e1a5a\Release\SDL3.dll'))
               What = 'SDL3-build\build-unfiltered-91e1a5a\Release\SDL3.dll: S103' }
            @{ Want = @('S108_*', 'S112_*', 'S115_*'); AnyOf = @(); AllOf = @((Join-Path $release 'SDL3.dll'))
               What = ((Split-Path $release -Leaf) + '\SDL3.dll: S108, S112, S115') }
        )
        foreach ($n in $needs) {
            if (-not (Wants $n.Want)) { continue }
            $met = $true
            if ($n.AnyOf.Count -gt 0 -and @($n.AnyOf | Where-Object { Test-Path -LiteralPath $_ }).Count -eq 0) { $met = $false }
            foreach ($f in $n.AllOf) { if (-not (Test-Path -LiteralPath $f)) { $met = $false } }
            if (-not $met) { $missing.Add('the SDL build ' + $n.What + ' (beside ' + $parent + ')') }
        }
    }
    return , $missing
}

$script:MachineFacts = Get-MachineFacts
$missingPrereqs = Get-MissingPrerequisites -Facts $script:MachineFacts
if ($missingPrereqs.Count -gt 0) {
    Write-Host ''
    Write-Host 'This machine lacks what the selected scenarios need, so no scenario runs:' -ForegroundColor Red
    foreach ($m in $missingPrereqs) { Write-Host ('  - ' + $m) -ForegroundColor Red }
    Write-Host '  Stage or set each one, or select only the scenarios this machine can run (-Filter).' -ForegroundColor Yellow
    exit 2
}
Write-Host 'Prerequisites: every selected scenario has what it needs on this machine.'
$notHere = @($script:NotQualifyingParts.Keys | Where-Object { $script:MachineFacts[$_] })
if ($notHere.Count -eq 0) {
    Write-Host 'Qualifying: every scenario part qualifies on this machine.'
} else {
    Write-Host 'Not qualifying on this machine, so their skip lines pass and the summary lists them apart:'
    foreach ($k in $notHere) { Write-Host ('  * ' + $script:NotQualifyingParts[$k]) }
}

$totalSw = [System.Diagnostics.Stopwatch]::StartNew()

# S73 runs in Windows Sandbox, fifteen sandboxes one after the other, twelve
# on ARM64, for about four minutes. The sandboxes add no devnode to this
# machine and its probe loads no HIDMaestro.Core.dll here, so it starts now,
# beside S01 to S72, and its slot collects the result.
$script:S73Run = $null
if ('S73_Usbip_Clean_Install' -like $Filter) {
    $script:S73Run = Start-BackgroundProbe -Dir 'usbip_install_check' -Exe 'UsbipInstallCheck.exe'
}
# S101's removal in Windows Sandbox, about 20 s inside the sandbox, starts
# once no other sandbox runs: here when S73 is not in the run, otherwise once
# S73's slot has collected its sandbox.
$script:S101Run = $null
$s101 = 'S101_Uninstall' -like $Filter
if ($s101 -and -not $script:S73Run) {
    $script:S101Run = Start-BackgroundProbe -Dir 'uninstall_check' -Exe 'UninstallCheck.exe' -Arguments 'sandbox' -Tag 'sandbox'
}

$switchesBefore = Read-Switches
Write-Host ('Switches: ' + (@($switchesBefore.Keys | ForEach-Object { $_ + ' ' + $switchesBefore[$_] }) -join ', '))

$results = @()
$stoppedAt = $null
$stopWhy = 'the first failure (-StopOnFailure)'
try {
foreach ($s in $scenarios) {
    if ($s.Name -notlike $Filter) { continue }
    do {
        Wait-NoForeignHM
        try { $r = Test-Scenario -Name $s.Name -Body $s.Body }
        catch {
            # Whatever a scenario throws past its own handling is its FAIL,
            # and the run goes on to its summary.
            Write-Host ('  [FAIL] ' + $s.Name + ': ' + $_) -ForegroundColor Red
            $r = [PSCustomObject]@{ Name = $s.Name; Rerun = $false; Pass = $false; DurationMs = 0; Error = $_; Leftovers = @(); BaselineCount = 0; AfterCount = 0 }
        }
    } while ($r.Rerun)
    $results += $r
    # Without its guard the battery sends nothing more, whatever the switches.
    if (-not $r.Pass -and (Test-ScreenGuardClosed)) { $stoppedAt = $s.Name; $stopWhy = Get-ScreenGuardEnd; break }
    if ($StopOnFailure -and -not $r.Pass) { $stoppedAt = $s.Name; break }
    if ($s101 -and $s.Name -eq 'S73_Usbip_Clean_Install' -and -not $script:S101Run) {
        $script:S101Run = Start-BackgroundProbe -Dir 'uninstall_check' -Exe 'UninstallCheck.exe' -Arguments 'sandbox' -Tag 'sandbox'
    }
}
} finally { Stop-ScreenGuard }
$totalSw.Stop()
$switchesAfter = Read-Switches
if ($stoppedAt) {
    # S73's and S101's sandboxes run beside the scenarios. A stop ends them
    # with the rest.
    foreach ($bg in @($script:S73Run, $script:S101Run)) {
        if ($bg -and -not $bg.Error -and -not $bg.Process.HasExited) { Stop-HMProcessTree -Proc $bg.Process }
    }
    Write-Host ''
    Write-Host ('  Stopped at ' + $stoppedAt + ': ' + $stopWhy + '.') -ForegroundColor Red
}

# ====================================================================
#  Summary
# ====================================================================

Write-Host ''
Write-Host '============================================================'
Write-Host ' RESULTS'
Write-Host '============================================================'
$passed = @($results | Where-Object Pass)
$failed = @($results | Where-Object { -not $_.Pass })

foreach ($r in $results) {
    $tag = if ($r.Pass) { '[PASS]' } else { '[FAIL]' }
    $color = if ($r.Pass) { 'Green' } else { 'Red' }
    Write-Host ("  {0,-6} {1,-40} {2,6}ms" -f $tag, $r.Name, $r.DurationMs) -ForegroundColor $color
    if (-not $r.Pass -and $r.Leftovers.Count -gt 0) {
        foreach ($l in $r.Leftovers) {
            Write-Host ('         Leftover: ' + $l) -ForegroundColor Red
        }
    }
}

Write-Host ''
Write-Host ('  {0}/{1} PASSED, {2} FAILED, {3:N1}s total' -f $passed.Count, $results.Count, $failed.Count, ($totalSw.Elapsed.TotalSeconds))
Write-Host ''
$changed = @(foreach ($name in @(@($switchesBefore.Keys) + @($switchesAfter.Keys) | Select-Object -Unique)) {
    $was = if ($switchesBefore.Contains($name)) { $switchesBefore[$name] } else { 'not there' }
    $is = if ($switchesAfter.Contains($name)) { $switchesAfter[$name] } else { 'not there' }
    if ($was -ne $is) { $name + ' ' + $was + ' before and ' + $is + ' after' }
})
if ($changed.Count -gt 0) {
    Write-Host ('  Changed on this machine during the battery: ' + ($changed -join ', ')) -ForegroundColor Red
    Write-Host ''
}
if ($script:ByDesignTaken.Count -gt 0) {
    Write-Host ('  Not run ({0}): parts by design for another backend, architecture or driver policy or a state the battery must not change, and parts that do not qualify on this machine' -f $script:ByDesignTaken.Count)
    foreach ($t in $script:ByDesignTaken) { Write-Host ('    ' + $t) -ForegroundColor DarkYellow }
    Write-Host ''
}
if ($failed.Count -gt 0) {
    Write-Host '  Diag log: %TEMP%\HIDMaestro\teardown_diag.log' -ForegroundColor Yellow
    Write-Host ''
    exit 1
}
exit 0
