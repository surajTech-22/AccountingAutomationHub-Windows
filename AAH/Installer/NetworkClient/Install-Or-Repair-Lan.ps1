param(
    [string]$SourceDir = $PSScriptRoot
)

$ErrorActionPreference = 'Stop'
$Canonical = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'Programs\Accounting Automation Hub LAN\Application')).TrimEnd([IO.Path]::DirectorySeparatorChar,[IO.Path]::AltDirectorySeparatorChar)
$LegacyCanonical = [IO.Path]::GetFullPath('C:\Accounting Automation Hub LAN\Application').TrimEnd([IO.Path]::DirectorySeparatorChar,[IO.Path]::AltDirectorySeparatorChar)
$RoleMarker = 'AAH_INSTALLATION_ROLE'
$ModeMarker = 'AAH_NETWORK_CLIENT_MODE'
$PackageManifest = 'AAH_LAN_PACKAGE_FILES.txt'
$DynamicFiles = @(
    'AAH_MAIN_SERVER_ENDPOINT',
    'AAH_MAIN_SERVER_CA.cer',
    'AAH_MAIN_SERVER_CA_SHA256',
    'AAH_MAIN_SERVER_TLS.cer',
    'AAH_MAIN_SERVER_TLS_SHA256'
)
$LogRoot = Join-Path $env:LOCALAPPDATA 'Accounting Automation Hub LAN'
$LogPath = Join-Path $LogRoot 'AAH-LAN-RECOVERY.log'
New-Item -Path $LogRoot -ItemType Directory -Force | Out-Null

function Log([string]$Message) {
    try { Add-Content -Path $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Message) -Encoding UTF8 } catch { }
}
function Normalize([string]$Path) {
    return [IO.Path]::GetFullPath($Path).TrimEnd([IO.Path]::DirectorySeparatorChar,[IO.Path]::AltDirectorySeparatorChar)
}
function Test-LanPackage([string]$Folder) {
    $exe = Join-Path $Folder 'AccountingAutomationHub.exe'
    $mode = Join-Path $Folder $ModeMarker
    $role = Join-Path $Folder $RoleMarker
    $manifest = Join-Path $Folder $PackageManifest
    if (-not (Test-Path $exe -PathType Leaf)) { throw "LAN package executable is missing: $exe" }
    if (-not (Test-Path $mode -PathType Leaf)) { throw 'LAN package mode marker is missing.' }
    if (-not (Test-Path $role -PathType Leaf)) { throw 'LAN package role marker is missing.' }
    if ((Get-Content $role -Raw).Trim() -ne 'LanClient') { throw 'This is not a role-bound AAH LAN package.' }
    if (-not (Test-Path $manifest -PathType Leaf)) { throw 'LAN package application file manifest is missing.' }
}
function Is-VerifiedLanFolder([string]$Folder) {
    try {
        if (-not (Test-Path (Join-Path $Folder $ModeMarker) -PathType Leaf)) { return $false }
        $role = Join-Path $Folder $RoleMarker
        if ((Test-Path $role -PathType Leaf) -and (Get-Content $role -Raw).Trim() -ne 'LanClient') { return $false }
        return (Test-Path (Join-Path $Folder 'AccountingAutomationHub.exe') -PathType Leaf)
    } catch { return $false }
}
function Stop-KnownLanProcesses {
    $allowed = @($Canonical,$LegacyCanonical)
    foreach ($p in @(Get-Process -Name 'AccountingAutomationHub' -ErrorAction SilentlyContinue)) {
        try {
            $path = $p.Path
            if ([string]::IsNullOrWhiteSpace($path)) { continue }
            $folder = Normalize (Split-Path -Parent $path)
            if (-not ($allowed | Where-Object { $_.Equals($folder,[StringComparison]::OrdinalIgnoreCase) })) { continue }
            if (-not (Is-VerifiedLanFolder $folder)) { continue }
            Log "Stopping verified LAN process PID $($p.Id) at $folder before repair."
            try { $null = $p.CloseMainWindow() } catch { }
            try { Wait-Process -Id $p.Id -Timeout 3 -ErrorAction SilentlyContinue } catch { }
            if (-not $p.HasExited) {
                Stop-Process -Id $p.Id -Force -ErrorAction Stop
                try { Wait-Process -Id $p.Id -Timeout 15 -ErrorAction SilentlyContinue } catch { }
            }
        } catch {
            Log "Could not stop LAN PID $($p.Id): $($_.Exception.Message)"
            throw
        } finally { try { $p.Dispose() } catch { } }
    }
}
function Safe-Relative([string]$Relative) {
    $value = $Relative.Trim().Replace('/',[IO.Path]::DirectorySeparatorChar)
    if ([string]::IsNullOrWhiteSpace($value)) { return $null }
    if ([IO.Path]::IsPathRooted($value) -or $value.StartsWith('..')) { throw "Unsafe LAN package path rejected: $Relative" }
    $root = (Normalize $SourceDir) + [IO.Path]::DirectorySeparatorChar
    $full = [IO.Path]::GetFullPath((Join-Path $SourceDir $value))
    if (-not $full.StartsWith($root,[StringComparison]::OrdinalIgnoreCase)) { throw "Unsafe LAN package path rejected: $Relative" }
    return $value
}
function Copy-LanPackage {
    Test-LanPackage $SourceDir
    Stop-KnownLanProcesses
    New-Item -Path $Canonical -ItemType Directory -Force | Out-Null

    $incoming = @(Get-Content (Join-Path $SourceDir $PackageManifest) | ForEach-Object { Safe-Relative $_ } | Where-Object { $_ })
    if ($incoming.Count -eq 0) { throw 'LAN package manifest is empty.' }
    $previousManifest = Join-Path $Canonical $PackageManifest
    $previous = @()
    if (Test-Path $previousManifest -PathType Leaf) {
        $previous = @(Get-Content $previousManifest | ForEach-Object { $_.Trim().Replace('/',[IO.Path]::DirectorySeparatorChar) } | Where-Object { $_ })
    }

    $sourceNormalized = Normalize $SourceDir
    if (-not $sourceNormalized.Equals($Canonical,[StringComparison]::OrdinalIgnoreCase)) {
        foreach ($relative in $incoming) {
            $from = Join-Path $SourceDir $relative
            if (-not (Test-Path $from -PathType Leaf)) { continue }
            $to = Join-Path $Canonical $relative
            $parent = Split-Path -Parent $to
            if ($parent) { New-Item -Path $parent -ItemType Directory -Force | Out-Null }
            Copy-Item $from $to -Force
        }
        foreach ($name in $DynamicFiles) {
            $from = Join-Path $SourceDir $name
            if (Test-Path $from -PathType Leaf) { Copy-Item $from (Join-Path $Canonical $name) -Force }
        }
    }

    $incomingSet = @{}
    foreach ($x in $incoming) { $incomingSet[$x.ToLowerInvariant()] = $true }
    foreach ($relative in $previous) {
        if ($incomingSet.ContainsKey($relative.ToLowerInvariant())) { continue }
        if ([IO.Path]::IsPathRooted($relative) -or $relative.StartsWith('..')) { continue }
        $stale = [IO.Path]::GetFullPath((Join-Path $Canonical $relative))
        $canonicalRoot = $Canonical + [IO.Path]::DirectorySeparatorChar
        if (-not $stale.StartsWith($canonicalRoot,[StringComparison]::OrdinalIgnoreCase)) { continue }
        try { if (Test-Path $stale -PathType Leaf) { Remove-Item $stale -Force } } catch { }
    }

    Test-LanPackage $Canonical
    $exe = Join-Path $Canonical 'AccountingAutomationHub.exe'
    if (-not (Test-Path $exe -PathType Leaf)) { throw 'Canonical LAN executable is missing after repair.' }
    Log "Per-user canonical LAN application repaired successfully from $SourceDir to $Canonical."
}
function New-Shortcut([string]$Path,[string]$Exe) {
    try {
        New-Item -Path (Split-Path -Parent $Path) -ItemType Directory -Force | Out-Null
        $shell = New-Object -ComObject WScript.Shell
        $shortcut = $shell.CreateShortcut($Path)
        $shortcut.TargetPath = $Exe
        $shortcut.WorkingDirectory = $Canonical
        $shortcut.Arguments = '--network-client'
        $shortcut.Description = 'Accounting Automation Hub LAN'
        $shortcut.Save()
    } catch { Log "Shortcut creation failed for ${Path}: $($_.Exception.Message)" }
}
function Configure-CurrentUser {
    $exe = Join-Path $Canonical 'AccountingAutomationHub.exe'
    if (-not (Test-Path $exe -PathType Leaf)) { throw "Canonical LAN executable is missing: $exe" }

    $lanKey = 'HKCU:\Software\Accounting Automation Hub\LAN'
    New-Item -Path $lanKey -Force | Out-Null
    New-ItemProperty -Path $lanKey -Name InstallPath -Value $Canonical -PropertyType String -Force | Out-Null
    $version = (Get-Item $exe).VersionInfo.FileVersion
    if ([string]::IsNullOrWhiteSpace($version)) { $version = '4.0.0' }
    New-ItemProperty -Path $lanKey -Name Version -Value $version -PropertyType String -Force | Out-Null

    $uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\AccountingAutomationHubLAN'
    New-Item -Path $uninstallKey -Force | Out-Null
    New-ItemProperty -Path $uninstallKey -Name DisplayName -Value 'Accounting Automation Hub LAN' -PropertyType String -Force | Out-Null
    New-ItemProperty -Path $uninstallKey -Name DisplayVersion -Value $version -PropertyType String -Force | Out-Null
    New-ItemProperty -Path $uninstallKey -Name Publisher -Value 'Accounting Automation Hub' -PropertyType String -Force | Out-Null
    New-ItemProperty -Path $uninstallKey -Name InstallLocation -Value $Canonical -PropertyType String -Force | Out-Null
    New-ItemProperty -Path $uninstallKey -Name DisplayIcon -Value $exe -PropertyType String -Force | Out-Null
    $uninstallBat = Join-Path $Canonical 'UNINSTALL_AAH_LAN.bat'
    if (Test-Path $uninstallBat -PathType Leaf) {
        New-ItemProperty -Path $uninstallKey -Name UninstallString -Value ('cmd.exe /d /c ""{0}""' -f $uninstallBat) -PropertyType String -Force | Out-Null
    }
    New-ItemProperty -Path $uninstallKey -Name NoModify -Value 1 -PropertyType DWord -Force | Out-Null
    New-ItemProperty -Path $uninstallKey -Name NoRepair -Value 0 -PropertyType DWord -Force | Out-Null

    $desktop = Join-Path ([Environment]::GetFolderPath('Desktop')) 'Accounting Automation Hub LAN.lnk'
    $startMenu = Join-Path ([Environment]::GetFolderPath('Programs')) 'Accounting Automation Hub LAN.lnk'
    New-Shortcut $desktop $exe
    New-Shortcut $startMenu $exe
}
function Launch-And-Verify {
    $exe = Join-Path $Canonical 'AccountingAutomationHub.exe'
    Log "Launching AAH LAN under the current Windows user. User=$env:USERDOMAIN\$env:USERNAME; Exe=$exe"
    $launched = Start-Process -FilePath $exe -WorkingDirectory $Canonical -ArgumentList '--network-client' -PassThru
    if ($null -eq $launched) { throw 'Windows did not return a process for the AAH LAN launch.' }
    Log "AAH LAN launch returned PID $($launched.Id). Waiting 10 seconds for immediate-exit detection."
    Start-Sleep -Seconds 10
    try { $launched.Refresh() } catch { }
    if ($launched.HasExited) {
        $code = $launched.ExitCode
        Log "AAH LAN exited during startup verification. ExitCode=$code."
        throw "AAH LAN started but exited during the first 10 seconds with code $code. Run AAH_LAN_DIAGNOSE_AND_START.bat and send AAH-LAN-DIAGNOSTICS.txt."
    }
    Log "AAH LAN process is still running after 10 seconds. Startup UI/log now owns further diagnostics."
}

try {
    $SourceDir = Normalize $SourceDir
    Log "LAN repair started. Source=$SourceDir; Canonical=$Canonical; Legacy=$LegacyCanonical; User=$env:USERDOMAIN\$env:USERNAME"
    Test-LanPackage $SourceDir
    Copy-LanPackage
    Configure-CurrentUser
    Launch-And-Verify
    Write-Host ''
    Write-Host 'AAH LAN repair completed. The application was installed for this Windows user and started.' -ForegroundColor Green
    Write-Host "Install path: $Canonical"
    Write-Host "Recovery log: $LogPath"
    exit 0
} catch {
    Log ('LAN repair FAILED: ' + $_.Exception.Message)
    Write-Host ''
    Write-Host ('ERROR: ' + $_.Exception.Message) -ForegroundColor Red
    Write-Host "Recovery log: $LogPath" -ForegroundColor Yellow
    Write-Host 'If installation copied but AAH still does not appear, run AAH_LAN_DIAGNOSE_AND_START.bat from this package.' -ForegroundColor Yellow
    exit 1
}
