$ErrorActionPreference = 'Stop'
$Canonical = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'Programs\Accounting Automation Hub LAN\Application')).TrimEnd([IO.Path]::DirectorySeparatorChar,[IO.Path]::AltDirectorySeparatorChar)
$LegacyCanonical = [IO.Path]::GetFullPath('C:\Accounting Automation Hub LAN\Application').TrimEnd([IO.Path]::DirectorySeparatorChar,[IO.Path]::AltDirectorySeparatorChar)
$LogRoot = Join-Path $env:LOCALAPPDATA 'Accounting Automation Hub LAN'
$LogPath = Join-Path $LogRoot 'AAH-LAN-RECOVERY.log'
New-Item -Path $LogRoot -ItemType Directory -Force | Out-Null

function Log([string]$Message) { try { Add-Content -Path $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Message) -Encoding UTF8 } catch { } }
function Normalize([string]$Path) { return [IO.Path]::GetFullPath($Path).TrimEnd([IO.Path]::DirectorySeparatorChar,[IO.Path]::AltDirectorySeparatorChar) }
function Stop-CanonicalLan {
    $expectedExe = Normalize (Join-Path $Canonical 'AccountingAutomationHub.exe')
    foreach ($p in @(Get-Process -Name 'AccountingAutomationHub' -ErrorAction SilentlyContinue)) {
        try {
            $path = $p.Path
            if ([string]::IsNullOrWhiteSpace($path)) { continue }
            if (-not (Normalize $path).Equals($expectedExe,[StringComparison]::OrdinalIgnoreCase)) { continue }
            Log "Stopping verified per-user canonical LAN process PID $($p.Id) for uninstall."
            try { $null = $p.CloseMainWindow() } catch { }
            try { Wait-Process -Id $p.Id -Timeout 3 -ErrorAction SilentlyContinue } catch { }
            if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction Stop }
        } finally { try { $p.Dispose() } catch { } }
    }
}
function Remove-KnownApplicationFiles {
    if (-not (Test-Path $Canonical -PathType Container)) { Log 'Per-user canonical LAN folder is already absent.'; return }
    Stop-CanonicalLan
    $manifest = Join-Path $Canonical 'AAH_LAN_PACKAGE_FILES.txt'
    $known = @{}
    if (Test-Path $manifest -PathType Leaf) {
        foreach ($line in Get-Content $manifest) {
            $relative = $line.Trim().Replace('/',[IO.Path]::DirectorySeparatorChar)
            if ([string]::IsNullOrWhiteSpace($relative) -or [IO.Path]::IsPathRooted($relative) -or $relative.StartsWith('..')) { continue }
            $known[$relative.ToLowerInvariant()] = $relative
        }
    }
    foreach ($relative in $known.Values) {
        try {
            $full = [IO.Path]::GetFullPath((Join-Path $Canonical $relative))
            $root = $Canonical + [IO.Path]::DirectorySeparatorChar
            if (-not $full.StartsWith($root,[StringComparison]::OrdinalIgnoreCase)) { continue }
            if (Test-Path $full -PathType Leaf) { Remove-Item $full -Force -ErrorAction Stop }
        } catch { Log "Could not remove application file ${relative}: $($_.Exception.Message)" }
    }
    try { Remove-Item $Canonical -Recurse -Force -ErrorAction SilentlyContinue } catch { }
    Log 'Per-user canonical LAN application binaries were removed. Protected LAN data/credentials were intentionally preserved.'
}
function Cleanup-CurrentUser {
    foreach ($shortcut in @(
        (Join-Path ([Environment]::GetFolderPath('Desktop')) 'Accounting Automation Hub LAN.lnk'),
        (Join-Path ([Environment]::GetFolderPath('Programs')) 'Accounting Automation Hub LAN.lnk')
    )) { try { if (Test-Path $shortcut -PathType Leaf) { Remove-Item $shortcut -Force } } catch { } }

    try { Remove-Item 'HKCU:\Software\Accounting Automation Hub\LAN' -Recurse -Force -ErrorAction SilentlyContinue } catch { }
    try { Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\AccountingAutomationHubLAN' -Recurse -Force -ErrorAction SilentlyContinue } catch { }
    try {
        $runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
        $current = (Get-ItemProperty -Path $runKey -Name 'Accounting Automation Hub' -ErrorAction SilentlyContinue).'Accounting Automation Hub'
        if ($current -and $current.IndexOf($Canonical,[StringComparison]::OrdinalIgnoreCase) -ge 0) {
            Remove-ItemProperty -Path $runKey -Name 'Accounting Automation Hub' -ErrorAction SilentlyContinue
        }
    } catch { }
}

try {
    Log "Per-user LAN uninstall started. Canonical=$Canonical; User=$env:USERDOMAIN\$env:USERNAME"
    Remove-KnownApplicationFiles
    Cleanup-CurrentUser
    Write-Host ''
    Write-Host 'Accounting Automation Hub LAN application has been uninstalled for this Windows user.' -ForegroundColor Green
    Write-Host 'Protected LAN credentials/data and the Main Server device registration were preserved.'
    if (Test-Path $LegacyCanonical -PathType Container) {
        Write-Host "A legacy machine-root folder still exists at $LegacyCanonical. It is no longer the canonical install and is not required for the new per-user LAN app." -ForegroundColor Yellow
    }
    exit 0
} catch {
    Log ('LAN uninstall FAILED: ' + $_.Exception.Message)
    Write-Host ''
    Write-Host ('ERROR: ' + $_.Exception.Message) -ForegroundColor Red
    Write-Host "Recovery log: $LogPath" -ForegroundColor Yellow
    exit 1
}
