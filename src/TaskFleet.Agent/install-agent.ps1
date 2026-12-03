<#
Installs the TaskFleet agent as a Windows service, or removes it again.

Run from an elevated PowerShell in the folder that holds TaskFleet.Agent.exe:

    .\install-agent.ps1 -ServerUrl http://taskfleet:5080 -ApiKey <key>
    .\install-agent.ps1 -Uninstall

The files are copied to C:\Program Files\TaskFleet\Agent unless -InstallDir says otherwise.
#>
param(
    [string]$ServerUrl,
    [string]$ApiKey,
    [string]$ServerName,
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'TaskFleet\Agent'),
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$name = 'TaskFleet Agent'

$me = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this from an elevated PowerShell.'
}

# A re-install starts from a clean service entry.
$existing = Get-Service $name -ErrorAction SilentlyContinue
if ($existing) {
    if ($existing.Status -ne 'Stopped') { Stop-Service $name }
    sc.exe delete $name | Out-Null
    Start-Sleep -Seconds 2
}

if ($Uninstall) {
    if ($existing) {
        Write-Host "Removed the '$name' service. The files in $InstallDir and the state file under C:\ProgramData\TaskFleet were left in place."
    } else {
        Write-Host "The '$name' service was not installed."
    }
    return
}

if (-not $ServerUrl -or -not $ApiKey) {
    throw 'ServerUrl and ApiKey are required, for example: .\install-agent.ps1 -ServerUrl http://taskfleet:5080 -ApiKey <key>'
}

$source = $PSScriptRoot
if (-not (Test-Path (Join-Path $source 'TaskFleet.Agent.exe'))) {
    throw 'TaskFleet.Agent.exe is not next to this script. Run it from the published agent folder.'
}
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
if ((Resolve-Path $InstallDir).Path -ne (Resolve-Path $source).Path) {
    Copy-Item -Path (Join-Path $source '*') -Destination $InstallDir -Recurse -Force
}

$settingsPath = Join-Path $InstallDir 'appsettings.json'
$settings = Get-Content $settingsPath -Raw | ConvertFrom-Json
$settings.Agent.ServerUrl = $ServerUrl
$settings.Agent.ApiKey = $ApiKey
if ($ServerName) { $settings.Agent.ServerName = $ServerName }
$settings | ConvertTo-Json -Depth 5 | Set-Content $settingsPath -Encoding UTF8

$exe = Join-Path $InstallDir 'TaskFleet.Agent.exe'
New-Service -Name $name -DisplayName $name -BinaryPathName "`"$exe`"" -StartupType Automatic `
    -Description "Reports this machine's scheduled tasks and their run history to the TaskFleet server." | Out-Null
sc.exe failure $name reset= 86400 actions= restart/60000/restart/60000/restart/60000 | Out-Null
Start-Service $name

$shownAs = if ($ServerName) { $ServerName } else { $env:COMPUTERNAME }
Write-Host "Installed and started '$name' from $InstallDir."
Write-Host "It reports to $ServerUrl as $shownAs. The machine should show up in the dashboard within a minute."
Write-Host "If it does not, look in the Application event log for TaskFleet entries."
