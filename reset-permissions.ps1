# Repairs the permissions of this workspace.
#
# Two separate things have bitten the capture projects, and they pull in opposite directions:
#
# 1. A file or folder can carry an explicit integrity label. The workspace root is Low; anything marked Medium cannot
#    be written by a Low-integrity process (tooling, sandboxed shells), which shows up as "Access to the path ... is
#    denied" during a build.
#
# 2. The AmbilightCaptureServerDesktopApp tray icon only appears when it runs at **Medium** integrity - Explorer
#    ignores notification icons from lower-integrity processes. So for that project Medium is the *desired* state,
#    not a fault, and resetting it to Low is what makes the icon vanish.
#
# Therefore: this script restores ordinary permissions and unblocks the files (which is what actually fixed the icon
# the first time), leaves the labels at Medium by default, and only lowers them when you ask for it.
#
# Usage:
#   .\reset-permissions.ps1             # repair permissions + unblock, keep labels as they are
#   .\reset-permissions.ps1 -Low        # also set the capture projects to Low (needed by sandboxed tooling)
#   .\reset-permissions.ps1 -All        # every project folder
[CmdletBinding()]
param(
    [switch]$All,
    [switch]$Low
)

$ErrorActionPreference = 'Stop'
$root = if ($PSScriptRoot) { $PSScriptRoot } else { (Get-Location).Path }

$paths = if ($All) {
    @('Server', 'Frontend', 'AmbilightCaptureServer', 'AmbilightCaptureServerDesktopApp')
} else {
    @('AmbilightCaptureServer', 'AmbilightCaptureServerDesktopApp')
}

foreach ($relative in $paths) {
    $path = Join-Path $root $relative
    if (-not (Test-Path -LiteralPath $path)) {
        Write-Host "skip  $relative (not present)"
        continue
    }

    # Inherited permissions back in place, and no "downloaded from the internet" mark on any file: both have caused
    # silent failures (denied writes, missing tray icon) that look like code bugs.
    icacls $path /reset /T /C /Q | Out-Null
    Get-ChildItem -LiteralPath $path -Recurse -File -ErrorAction SilentlyContinue | Unblock-File -ErrorAction SilentlyContinue

    if ($Low) {
        icacls $path /setintegritylevel '(OI)(CI)L' /T /C /Q | Out-Null
    }

    $label = (icacls $path | Select-String -Pattern 'Mandatory Label' | ForEach-Object { ($_.Line -replace '\s+', ' ').Trim() })
    Write-Host "fixed $relative"
    Write-Host "      label: $label"
}

Write-Host ''
Write-Host 'If the tray icon is still missing, the desktop app needs its executable at Medium integrity:'
Write-Host '  icacls "AmbilightCaptureServerDesktopApp\bin\Release\net8.0-windows\ambilight-capture-desktop.exe" /setintegritylevel M'
