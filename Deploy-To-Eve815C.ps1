#Requires -Version 5.1
<#
.SYNOPSIS
  Build EveLauncher (LinLauncher.exe) and deploy to target client directory with backup + SHA256 check.

.EXAMPLE
  .\Deploy-To-Eve815C.ps1 -ClientDir .\client
  .\Deploy-To-Eve815C.ps1 -ClientDir .\client -SkipBuild
  .\Deploy-To-Eve815C.ps1 -ClientDir .\client -SourceExe '.\bin\Release\net48\LinLauncher.exe' -SkipBuild
  .\Deploy-To-Eve815C.ps1 -ClientDir .\client -DryRun -SkipBuild -SourceExe '.\bin\Release\net48\LinLauncher.exe'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ClientDir,
    [string]$ProjectDir,
    [string]$SourceExe,
    [switch]$SkipBuild,
    [switch]$Force,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'

function Write-Step([string]$msg) { Write-Host "[*] $msg" -ForegroundColor Cyan }
function Write-Ok([string]$msg) { Write-Host "[OK] $msg" -ForegroundColor Green }
function Write-Warn2([string]$msg) { Write-Host "[!!] $msg" -ForegroundColor Yellow }
function Fail([string]$msg) { Write-Host "[FAIL] $msg" -ForegroundColor Red; exit 1 }

if ([string]::IsNullOrWhiteSpace($ProjectDir)) {
    if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) {
        $ProjectDir = $PSScriptRoot
    } else {
        $ProjectDir = Split-Path -Parent $MyInvocation.MyCommand.Path
    }
}

$stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
$defaultOut = Join-Path $ProjectDir 'bin\Release\net48\LinLauncher.exe'
$csproj = Join-Path $ProjectDir 'EveLauncher.csproj'
$target = Join-Path $ClientDir 'LinLauncher.exe'
$ini = Join-Path $ClientDir 'EveLauncher.ini'
$log = Join-Path $ClientDir 'LinLauncher.log'

if (-not (Test-Path -LiteralPath $ClientDir)) { Fail "client_dir not found: $ClientDir" }
if (-not (Test-Path -LiteralPath $csproj)) { Fail "project not found: $csproj" }

$running = @()
foreach ($n in @('LinLauncher', 'LinLogin', 'Lin', 'Lineage')) {
    $running += @(Get-Process -Name $n -ErrorAction SilentlyContinue)
}
if ($running.Count -gt 0 -and -not $Force) {
    $names = ($running | Select-Object -ExpandProperty Name -Unique) -join ', '
    Fail "close these processes first (or pass -Force): $names"
}
if ($running.Count -gt 0 -and $Force) {
    $names = ($running | Select-Object -ExpandProperty Name -Unique) -join ', '
    Write-Warn2 "Force: ignoring running processes: $names"
}

if (-not $SkipBuild) {
    Write-Step 'dotnet build -c Release (x86 / net48)'
    Push-Location $ProjectDir
    try {
        & dotnet build $csproj -c Release --nologo
        if ($LASTEXITCODE -ne 0) { Fail "build failed exit=$LASTEXITCODE" }
    } finally {
        Pop-Location
    }
    $SourceExe = $defaultOut
} elseif ([string]::IsNullOrWhiteSpace($SourceExe)) {
    $SourceExe = $defaultOut
}

if (-not (Test-Path -LiteralPath $SourceExe)) { Fail "source exe not found: $SourceExe" }

$srcHash = (Get-FileHash -Algorithm SHA256 -Path $SourceExe).Hash
$srcInfo = Get-Item -LiteralPath $SourceExe
Write-Step ("source={0} size={1} sha256={2}" -f $SourceExe, $srcInfo.Length, $srcHash.Substring(0, 16).ToLowerInvariant())

$bakDir = Join-Path $ClientDir ("backup_launcher\{0}" -f $stamp)
if (-not $DryRun) {
    New-Item -ItemType Directory -Path $bakDir -Force | Out-Null
}

if (Test-Path -LiteralPath $target) {
    $oldHash = (Get-FileHash -Algorithm SHA256 -Path $target).Hash
    Write-Step ("live={0} sha256={1}" -f $target, $oldHash.Substring(0, 16).ToLowerInvariant())
    if ($oldHash -eq $srcHash) {
        Write-Ok 'target already matches source hash; no copy needed'
        Write-Host ''
        Write-Host 'Accept checklist:'
        Write-Host '  1) EveLauncher.ini [patch] enable=1'
        Write-Host '  2) Launch via eve815C\LinLauncher.exe and enter a character'
        Write-Host '  3) LinLauncher.log should show multiple patch VA writes'
        Write-Host '  4) Stay in-world >= 2 min with no new LinError/LinDump'
        exit 0
    }

    $bakExe = Join-Path $bakDir 'LinLauncher.exe'
    if ($DryRun) {
        Write-Warn2 "DryRun: would backup to $bakExe"
    } else {
        Copy-Item -LiteralPath $target -Destination $bakExe -Force
        if (Test-Path -LiteralPath $ini) {
            Copy-Item -LiteralPath $ini -Destination (Join-Path $bakDir 'EveLauncher.ini') -Force
        }
        $restorePath = Join-Path $bakDir 'RESTORE.txt'
        $restore = @(
            'Restore after closing game + LinLauncher:'
            ("  copy /Y `"$bakExe`" `"$target`"")
            ''
            ("Source: $SourceExe")
            ("Source SHA256: $srcHash")
            ("Old SHA256: $oldHash")
            ("Stamp: $stamp")
        ) -join [Environment]::NewLine
        Set-Content -LiteralPath $restorePath -Value $restore -Encoding ASCII
        Write-Ok "backup -> $bakDir"
    }
} else {
    Write-Warn2 'live LinLauncher.exe missing; will install fresh'
}

if ($DryRun) {
    Write-Warn2 "DryRun: would copy $SourceExe -> $target"
    exit 0
}

Copy-Item -LiteralPath $SourceExe -Destination $target -Force
$dstHash = (Get-FileHash -Algorithm SHA256 -Path $target).Hash
if ($dstHash -ne $srcHash) {
    Fail "post-copy hash mismatch src=$srcHash dst=$dstHash"
}
Write-Ok ("deployed sha256={0}" -f $dstHash.Substring(0, 16).ToLowerInvariant())

if (Test-Path -LiteralPath $ini) {
    $iniText = Get-Content -LiteralPath $ini -Raw
    if ($iniText -match '(?ims)\[patch\][^\[]*?^\s*enable\s*=\s*0\s*$') {
        Write-Warn2 'EveLauncher.ini [patch] enable=0 — guards OFF. Set enable=1 for production.'
    } elseif ($iniText -match '(?ims)\[patch\][^\[]*?^\s*enable\s*=\s*1\s*$') {
        Write-Ok 'EveLauncher.ini [patch] enable=1'
    } else {
        Write-Warn2 'EveLauncher.ini [patch] enable not found; confirm manually'
    }
}

Write-Host ''
Write-Host '===== AFTER DEPLOY =====' -ForegroundColor Cyan
Write-Host '1) Close leftover LinLogin/Lin.bin; start only eve815C\LinLauncher.exe'
Write-Host '2) Check LinLauncher.log for multiple patch VA lines'
Write-Host '3) Enter world >= 2 minutes; no new LinError_/LinDump_'
Write-Host "4) Rollback help: $bakDir\RESTORE.txt"
Write-Host "log: $log"
exit 0
