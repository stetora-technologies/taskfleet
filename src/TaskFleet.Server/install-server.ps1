<#
Installs the TaskFleet server as a Windows service, or removes it again.

Run from an elevated PowerShell in the folder that holds TaskFleet.Server.exe:

    .\install-server.ps1                  # makes a key and prints it
    .\install-server.ps1 -ApiKey <key>    # uses yours
    .\install-server.ps1 -Uninstall

The files are copied to C:\Program Files\TaskFleet\Server unless -InstallDir says otherwise.
The database is the data folder next to the exe. An uninstall leaves it alone.
#>
param(
    [string]$ApiKey,
    [int]$Port = 5080,
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'TaskFleet\Server'),
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$name = 'TaskFleet Server'

$me = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this from an elevated PowerShell.'
}

# A re-install starts from a clean service entry and firewall rule.
$existing = Get-Service $name -ErrorAction SilentlyContinue
if ($existing) {
    if ($existing.Status -ne 'Stopped') { Stop-Service $name }
    sc.exe delete $name | Out-Null
    Start-Sleep -Seconds 2
}
Get-NetFirewallRule -DisplayName $name -ErrorAction SilentlyContinue | Remove-NetFirewallRule

if ($Uninstall) {
    if ($existing) {
        Write-Host "Removed the '$name' service and its firewall rule. The files and the database in $InstallDir were left in place."
    } else {
        Write-Host "The '$name' service was not installed."
    }
    return
}

$generated = $false
if (-not $ApiKey) {
    $bytes = New-Object byte[] 32
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    $ApiKey = [Convert]::ToBase64String($bytes)
    $generated = $true
}
if ($ApiKey.Trim().Length -lt 16) {
    throw 'The key must be at least 16 characters. Leave -ApiKey out to have one made.'
}

$source = $PSScriptRoot
if (-not (Test-Path (Join-Path $source 'TaskFleet.Server.exe'))) {
    throw 'TaskFleet.Server.exe is not next to this script. Run it from the published server folder.'
}
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
if ((Resolve-Path $InstallDir).Path -ne (Resolve-Path $source).Path) {
    Copy-Item -Path (Join-Path $source '*') -Destination $InstallDir -Recurse -Force
}

$settingsPath = Join-Path $InstallDir 'appsettings.json'
$settings = Get-Content $settingsPath -Raw | ConvertFrom-Json
$settings.TaskFleet.ApiKey = $ApiKey
$settings.Urls = "http://*:$Port"
$settings | ConvertTo-Json -Depth 5 | Set-Content $settingsPath -Encoding UTF8

New-NetFirewallRule -DisplayName $name -Direction Inbound -Protocol TCP -LocalPort $Port -Action Allow | Out-Null

$exe = Join-Path $InstallDir 'TaskFleet.Server.exe'
New-Service -Name $name -DisplayName $name -BinaryPathName "`"$exe`"" -StartupType Automatic `
    -Description 'Dashboard and API for the scheduled tasks on every server that runs a TaskFleet agent.' | Out-Null
sc.exe failure $name reset= 86400 actions= restart/60000/restart/60000/restart/60000 | Out-Null
Start-Service $name

Write-Host "Installed and started '$name' from $InstallDir."
Write-Host "Dashboard: http://$($env:COMPUTERNAME):$Port"
if ($generated) {
    Write-Host 'API key. Agents and the dashboard both use it; keep it somewhere safe:'
    Write-Host "  $ApiKey"
}
Write-Host "The service runs as LocalSystem. A plain local account with write access to $InstallDir\data is enough if you prefer."
Write-Host 'Put HTTPS in front of it before agents reach it across a network you do not control.'
