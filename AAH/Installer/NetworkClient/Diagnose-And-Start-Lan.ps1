$ErrorActionPreference = 'Continue'
$Canonical = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'Programs\Accounting Automation Hub LAN\Application')).TrimEnd([IO.Path]::DirectorySeparatorChar,[IO.Path]::AltDirectorySeparatorChar)
$Legacy = [IO.Path]::GetFullPath('C:\Accounting Automation Hub LAN\Application').TrimEnd([IO.Path]::DirectorySeparatorChar,[IO.Path]::AltDirectorySeparatorChar)
$Root = Join-Path $env:LOCALAPPDATA 'Accounting Automation Hub LAN'
$Out = Join-Path $Root 'AAH-LAN-DIAGNOSTICS.txt'
$StartupLog = Join-Path $Root 'AAH-LAN-STARTUP.log'
$RecoveryLog = Join-Path $Root 'AAH-LAN-RECOVERY.log'
$UpdateLog = Join-Path $Root 'AAH-LAN-UPDATE.log'
New-Item -Path $Root -ItemType Directory -Force | Out-Null

$lines = New-Object System.Collections.Generic.List[string]
function Add([string]$Text='') { $lines.Add($Text) }
function Section([string]$Text) { Add ''; Add ('==== ' + $Text + ' ====') }
function Safe([scriptblock]$Block) { try { & $Block } catch { '<ERROR> ' + $_.Exception.Message } }
function Tail([string]$Path,[int]$Count=80) {
    if (-not (Test-Path $Path -PathType Leaf)) { return '<not found>' }
    try { return ((Get-Content $Path -Tail $Count -ErrorAction Stop) -join [Environment]::NewLine) } catch { return '<read failed> ' + $_.Exception.Message }
}

Add 'Accounting Automation Hub LAN Diagnostics'
Add ('Generated: ' + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz'))
Add ('Windows user: ' + $env:USERDOMAIN + '\' + $env:USERNAME)
Add ('Computer: ' + $env:COMPUTERNAME)
Add ('PowerShell: ' + $PSVersionTable.PSVersion.ToString())
Add ('OS: ' + [Environment]::OSVersion.VersionString)
Add ('64-bit OS: ' + [Environment]::Is64BitOperatingSystem)
Add ('64-bit process: ' + [Environment]::Is64BitProcess)
Add ('Canonical: ' + $Canonical)
Add ('Legacy: ' + $Legacy)

Section 'Canonical application files'
$exe = Join-Path $Canonical 'AccountingAutomationHub.exe'
foreach ($name in @('AccountingAutomationHub.exe','AAH_INSTALLATION_ROLE','AAH_NETWORK_CLIENT_MODE','AAH_LAN_SHARE_PACKAGE','AAH_LAN_PACKAGE_FILES.txt','AAH_MAIN_SERVER_ENDPOINT','AAH_MAIN_SERVER_CA.cer','AAH_MAIN_SERVER_TLS.cer')) {
    $path = Join-Path $Canonical $name
    if (Test-Path $path -PathType Leaf) {
        $item = Get-Item $path
        Add ("PRESENT {0} size={1} modified={2}" -f $name,$item.Length,$item.LastWriteTime)
    } else { Add ('MISSING ' + $name) }
}
if (Test-Path $exe -PathType Leaf) {
    $vi = (Get-Item $exe).VersionInfo
    Add ('FileVersion: ' + $vi.FileVersion)
    Add ('ProductVersion: ' + $vi.ProductVersion)
    Add ('SHA256: ' + (Safe { (Get-FileHash $exe -Algorithm SHA256).Hash }))
    Add ('Authenticode: ' + (Safe { (Get-AuthenticodeSignature $exe).Status.ToString() }))
    Add ('Zone.Identifier: ' + (Safe {
        $z = Get-Item -Path $exe -Stream Zone.Identifier -ErrorAction Stop
        if ($z) { (Get-Content -Path $exe -Stream Zone.Identifier -Raw) } else { '<none>' }
    }))
}
Add ('Role: ' + (Safe { (Get-Content (Join-Path $Canonical 'AAH_INSTALLATION_ROLE') -Raw).Trim() }))
Add ('Endpoint: ' + (Safe { (Get-Content (Join-Path $Canonical 'AAH_MAIN_SERVER_ENDPOINT') -Raw).Trim() }))

Section 'Folder access / ACL'
Add ('Canonical exists: ' + (Test-Path $Canonical -PathType Container))
Add ('Canonical ACL: ' + (Safe { (Get-Acl $Canonical).Sddl }))
$probe = Join-Path $Canonical ('.aah-diag-write-' + [Guid]::NewGuid().ToString('N'))
try {
    New-Item -Path $Canonical -ItemType Directory -Force | Out-Null
    Set-Content -Path $probe -Value 'probe' -Encoding ASCII -Force
    Remove-Item $probe -Force
    Add 'Current user write test: PASS'
} catch { Add ('Current user write test: FAIL - ' + $_.Exception.Message) }

Section 'Running AAH processes'
$procs = @(Get-Process -Name 'AccountingAutomationHub' -ErrorAction SilentlyContinue)
if ($procs.Count -eq 0) { Add '<none>' }
foreach ($p in $procs) {
    try { Add ("PID={0}; Session={1}; Start={2}; Path={3}" -f $p.Id,$p.SessionId,$p.StartTime,$p.Path) }
    catch { Add ("PID={0}; details unavailable: {1}" -f $p.Id,$_.Exception.Message) }
    try { $p.Dispose() } catch { }
}

Section 'Recent AAH startup log'
Add (Tail $StartupLog 120)
Section 'Recent LAN recovery log'
Add (Tail $RecoveryLog 120)
Section 'Recent LAN update log'
Add (Tail $UpdateLog 120)

Section 'Recent Windows Application / .NET errors mentioning AAH'
try {
    $since = (Get-Date).AddHours(-6)
    $events = Get-WinEvent -FilterHashtable @{LogName='Application'; StartTime=$since; Level=2} -ErrorAction Stop | Where-Object {
        $_.ProviderName -in @('Application Error','.NET Runtime','Windows Error Reporting') -and $_.Message -match 'AccountingAutomationHub|Accounting Automation Hub'
    } | Select-Object -First 30
    if (-not $events) { Add '<none found>' }
    foreach ($ev in $events) {
        Add ("Time={0}; Provider={1}; Id={2}" -f $ev.TimeCreated,$ev.ProviderName,$ev.Id)
        Add (($ev.Message -replace "`r?`n",' | '))
    }
} catch { Add ('Application event query failed: ' + $_.Exception.Message) }

Section 'Recent Code Integrity / Smart App Control events'
try {
    $since = (Get-Date).AddHours(-6)
    $events = Get-WinEvent -FilterHashtable @{LogName='Microsoft-Windows-CodeIntegrity/Operational'; StartTime=$since; Id=3076,3077} -ErrorAction Stop | Select-Object -First 40
    $matched = @($events | Where-Object { $_.Message -match 'AccountingAutomationHub|Accounting Automation Hub' })
    if ($matched.Count -eq 0) { Add '<no AAH-related 3076/3077 events found>' }
    foreach ($ev in $matched) {
        Add ("Time={0}; Id={1}" -f $ev.TimeCreated,$ev.Id)
        Add (($ev.Message -replace "`r?`n",' | '))
    }
} catch { Add ('Code Integrity event query failed/unavailable: ' + $_.Exception.Message) }

Section 'Recent AppLocker executable/script events'
foreach ($logName in @('Microsoft-Windows-AppLocker/EXE and DLL','Microsoft-Windows-AppLocker/MSI and Script')) {
    try {
        $since = (Get-Date).AddHours(-6)
        $events = Get-WinEvent -FilterHashtable @{LogName=$logName; StartTime=$since} -ErrorAction Stop | Where-Object {
            $_.Id -in @(8003,8004,8006,8007,8028,8029) -and $_.Message -match 'AccountingAutomationHub|Accounting Automation Hub'
        } | Select-Object -First 30
        if (-not $events) { Add ("${logName}: <none found>") }
        foreach ($ev in $events) {
            Add ("Log={0}; Time={1}; Id={2}" -f $logName,$ev.TimeCreated,$ev.Id)
            Add (($ev.Message -replace "`r?`n",' | '))
        }
    } catch { Add ("${logName}: query failed/unavailable - " + $_.Exception.Message) }
}

Section 'Start attempt'
if (-not (Test-Path $exe -PathType Leaf)) {
    Add 'START NOT ATTEMPTED: canonical executable is missing.'
    $lines | Set-Content -Path $Out -Encoding UTF8
    Write-Host "AAH LAN executable is missing. Run INSTALL_OR_REPAIR_AAH_LAN.bat first." -ForegroundColor Red
    Write-Host "Diagnostics: $Out"
    exit 2
}
try {
    Add ('Starting: ' + $exe + ' --network-client')
    $p = Start-Process -FilePath $exe -WorkingDirectory $Canonical -ArgumentList '--network-client' -PassThru
    Add ('Start returned PID=' + $p.Id)
    Start-Sleep -Seconds 12
    try { $p.Refresh() } catch { }
    if ($p.HasExited) {
        Add ('RESULT: process exited within 12 seconds. ExitCode=' + $p.ExitCode)
    } else {
        Add 'RESULT: process still running after 12 seconds. Check the visible AAH startup window and AAH-LAN-STARTUP.log.'
    }
} catch { Add ('START FAILED: ' + $_.Exception.GetType().FullName + ': ' + $_.Exception.Message) }

Section 'Startup log after start attempt'
Add (Tail $StartupLog 160)
$lines | Set-Content -Path $Out -Encoding UTF8
Write-Host "Diagnostics complete: $Out" -ForegroundColor Green
exit 0
