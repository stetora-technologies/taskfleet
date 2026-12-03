<#
Installs the TaskFleet agent as a Windows service, upgrades an existing install, or removes it.

Run from an elevated PowerShell in the folder that holds TaskFleet.Agent.exe:

    .\install-agent.ps1 -ServerUrl http://taskfleet:5080 -ApiKey <ingest key>
    .\install-agent.ps1                                   # on an existing install: upgrade, settings kept
    .\install-agent.ps1 -Uninstall

Files go to C:\Program Files\TaskFleet\Agent unless -InstallDir says otherwise. An appsettings.json
already there is kept; only the values you pass change.
#>
param(
    [string]$ServerUrl,
    [string]$ApiKey,
    [string]$ServerName,
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'TaskFleet\Agent'),
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
function Fail($message) { Write-Host $message -ForegroundColor Red; exit 1 }
$name = 'TaskFleet Agent'

$me = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Fail 'Run this from an elevated PowerShell.'
}

function Remove-Installed {
    $existing = Get-Service $name -ErrorAction SilentlyContinue
    if ($existing) {
        if ($existing.Status -ne 'Stopped') { Stop-Service $name }
        sc.exe delete $name | Out-Null
        Start-Sleep -Seconds 2
    }
    return [bool]$existing
}

if ($Uninstall) {
    if (Remove-Installed) {
        Write-Host "Removed the '$name' service. The files in $InstallDir and the state file under C:\ProgramData\TaskFleet were left in place."
    } else {
        Write-Host "The '$name' service was not installed."
    }
    return
}

# Everything that can go wrong is checked before the running service is touched.
$source = $PSScriptRoot
if (-not (Test-Path (Join-Path $source 'TaskFleet.Agent.exe'))) {
    Fail 'TaskFleet.Agent.exe is not next to this script. Run it from the published agent folder.'
}

$installedSettings = Join-Path $InstallDir 'appsettings.json'
$settingsFrom = if (Test-Path $installedSettings) { $installedSettings } else { Join-Path $source 'appsettings.json' }
$settings = Get-Content $settingsFrom -Raw | ConvertFrom-Json

if ($ServerUrl) { $settings.Agent.ServerUrl = $ServerUrl }
if ($ApiKey) { $settings.Agent.ApiKey = $ApiKey }
if ($ServerName) { $settings.Agent.ServerName = $ServerName }

if (-not $settings.Agent.ApiKey -or -not $settings.Agent.ServerUrl -or $settings.Agent.ServerUrl -eq 'http://taskfleet-server:5080') {
    Fail 'ServerUrl and ApiKey are required on a first install, for example: .\install-agent.ps1 -ServerUrl http://taskfleet:5080 -ApiKey <key>'
}

# Now the install itself.
Remove-Installed | Out-Null
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
if ((Resolve-Path $InstallDir).Path -ne (Resolve-Path $source).Path) {
    Get-ChildItem $source -Exclude 'appsettings.json' | Copy-Item -Destination $InstallDir -Recurse -Force
}
$settings | ConvertTo-Json -Depth 5 | Set-Content $installedSettings -Encoding UTF8

$exe = Join-Path $InstallDir 'TaskFleet.Agent.exe'
New-Service -Name $name -DisplayName $name -BinaryPathName "`"$exe`"" -StartupType Automatic `
    -Description "Reports this machine's scheduled tasks and their run history to the TaskFleet server." | Out-Null
sc.exe failure $name reset= 86400 actions= restart/60000/restart/60000/restart/60000 | Out-Null
Start-Service $name

$shownAs = if ($settings.Agent.ServerName) { $settings.Agent.ServerName } else { $env:COMPUTERNAME }
Write-Host "Installed and started '$name' from $InstallDir."
Write-Host "It reports to $($settings.Agent.ServerUrl) as $shownAs. The machine should show up in the dashboard within a minute."
Write-Host "If it does not, look in the Application event log for TaskFleet entries."
