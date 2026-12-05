<#
Installs the TaskFleet server as a Windows service, upgrades an existing install, or removes it.

Run from an elevated PowerShell in the folder that holds TaskFleet.Server.exe:

    .\install-server.ps1                                   # first install: makes both keys and prints them
    .\install-server.ps1 -IngestKey <key> -DashboardKey <key>
    .\install-server.ps1 -ApiKey <key>                     # one key for agents and people
    .\install-server.ps1                                   # on an existing install: upgrade, settings kept
    .\install-server.ps1 -Uninstall

Files go to C:\Program Files\TaskFleet\Server unless -InstallDir says otherwise. An appsettings.json
already there is kept; only the values you pass change. The database is the data folder next to
the exe. An uninstall leaves both alone.
#>
param(
    [string]$IngestKey,
    [string]$DashboardKey,
    [string]$ApiKey,
    [int]$Port,
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'TaskFleet\Server'),
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
function Fail($message) { Write-Host $message -ForegroundColor Red; exit 1 }
$name = 'TaskFleet Server'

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
    Get-NetFirewallRule -DisplayName $name -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    return [bool]$existing
}

if ($Uninstall) {
    if (Remove-Installed) {
        Write-Host "Removed the '$name' service and its firewall rule. The files and the database in $InstallDir were left in place."
    } else {
        Write-Host "The '$name' service was not installed."
    }
    return
}

# Everything that can go wrong is checked before the running service is touched.
$source = $PSScriptRoot
if (-not (Test-Path (Join-Path $source 'TaskFleet.Server.exe'))) {
    Fail 'TaskFleet.Server.exe is not next to this script. Run it from the published server folder.'
}

$installedSettings = Join-Path $InstallDir 'appsettings.json'
$settingsFrom = if (Test-Path $installedSettings) { $installedSettings } else { Join-Path $source 'appsettings.json' }
$settings = Get-Content $settingsFrom -Raw | ConvertFrom-Json

function Set-Key($field, $value) {
    if ($value) { $settings.TaskFleet | Add-Member -NotePropertyName $field -NotePropertyValue $value -Force }
}
function Get-Key($field) {
    $p = $settings.TaskFleet.PSObject.Properties[$field]
    if ($p -and $p.Value) { "$($p.Value)".Trim() } else { '' }
}
function New-Key {
    $bytes = New-Object byte[] 32
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    [Convert]::ToBase64String($bytes)
}

Set-Key 'IngestKey' $IngestKey
Set-Key 'DashboardKey' $DashboardKey
Set-Key 'ApiKey' $ApiKey
if ($Port) { $settings.Urls = "http://*:$Port" }

$generated = $false
if (-not (Get-Key 'IngestKey') -and -not (Get-Key 'DashboardKey') -and -not (Get-Key 'ApiKey')) {
    Set-Key 'IngestKey' (New-Key)
    Set-Key 'DashboardKey' (New-Key)
    $generated = $true
}

# The same rules the server applies when it starts.
foreach ($field in 'IngestKey', 'DashboardKey', 'ApiKey') {
    $v = Get-Key $field
    if ($v -and $v.Length -lt 16) { Fail "TaskFleet:$field must be at least 16 characters." }
}
if (-not (Get-Key 'IngestKey') -and -not (Get-Key 'ApiKey')) { Fail 'Agents need a key. Pass -IngestKey, or -ApiKey for one key that does both.' }
if (-not (Get-Key 'DashboardKey') -and -not (Get-Key 'ApiKey')) { Fail 'The dashboard needs a key. Pass -DashboardKey, or -ApiKey for one key that does both.' }

# Alert settings the server would refuse, checked here too, so an upgrade never takes a working
# service down over a setting the old version let through.
function Get-Setting($path) {
    $node = $settings.TaskFleet
    foreach ($part in $path.Split(':')) {
        $p = if ($node) { $node.PSObject.Properties[$part] } else { $null }
        $node = if ($p) { $p.Value } else { $null }
    }
    if ($null -ne $node) { "$node".Trim() } else { '' }
}
function Test-Address($s) {
    try { $a = New-Object System.Net.Mail.MailAddress($s) } catch { return $false }
    # "a@x b@y" parses as a display name and an address: two addresses missing their comma.
    return -not ($a.DisplayName.Contains('@') -and -not $s.TrimEnd().EndsWith('>'))
}
$webhook = Get-Setting 'WebhookUrl'
if ($webhook) {
    $u = $null
    if (-not ([Uri]::TryCreate($webhook, [UriKind]::Absolute, [ref]$u) -and ($u.Scheme -eq 'http' -or $u.Scheme -eq 'https'))) {
        Fail 'TaskFleet:WebhookUrl must be an http or https address.'
    }
}
if (Get-Setting 'Email:Host') {
    if ((Get-Setting 'Email:Port') -eq '465') { Fail 'TaskFleet:Email:Port 465 is implicit TLS, which the server does not do. Use 587 with StartTls.' }
    if (-not (Test-Address (Get-Setting 'Email:From'))) { Fail 'TaskFleet:Email:From must be one email address.' }
    $to = @((Get-Setting 'Email:To').Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    if ($to.Count -eq 0 -or ($to | Where-Object { -not (Test-Address $_) })) { Fail 'TaskFleet:Email:To must be one or more email addresses, comma-separated.' }
}

$port = ([Uri]($settings.Urls -replace '\*', 'localhost')).Port

# Now the install itself.
Remove-Installed | Out-Null
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
if ((Resolve-Path $InstallDir).Path -ne (Resolve-Path $source).Path) {
    Get-ChildItem $source -Exclude 'appsettings.json' | Copy-Item -Destination $InstallDir -Recurse -Force
}
$settings | ConvertTo-Json -Depth 5 | Set-Content $installedSettings -Encoding UTF8

New-NetFirewallRule -DisplayName $name -Direction Inbound -Protocol TCP -LocalPort $port -Action Allow | Out-Null

$exe = Join-Path $InstallDir 'TaskFleet.Server.exe'
New-Service -Name $name -DisplayName $name -BinaryPathName "`"$exe`"" -StartupType Automatic `
    -Description 'Dashboard and API for the scheduled tasks on every server that runs a TaskFleet agent.' | Out-Null
sc.exe failure $name reset= 86400 actions= restart/60000/restart/60000/restart/60000 | Out-Null
Start-Service $name

Write-Host "Installed and started '$name' from $InstallDir."
Write-Host "Dashboard: http://$($env:COMPUTERNAME):$port"
if ($generated) {
    Write-Host 'Keys. Agents use the ingest key, people use the dashboard key. Keep them somewhere safe:'
    Write-Host "  IngestKey:    $(Get-Key 'IngestKey')"
    Write-Host "  DashboardKey: $(Get-Key 'DashboardKey')"
}
if (Get-Key 'ApiKey') {
    Write-Host 'ApiKey is set, so that one key still works for both agents and the dashboard. Remove it once every agent has its own key.'
}
Write-Host "The service runs as LocalSystem. A plain local account with write access to $InstallDir\data is enough if you prefer."
Write-Host 'Put HTTPS in front of it before agents reach it across a network you do not control.'
