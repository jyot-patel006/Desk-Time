<#
.SYNOPSIS
  One-shot setup of the NISS central SERVER on a dedicated Windows PC (e.g. 192.168.1.222):
  builds + publishes the API, builds the dashboard, applies DB migrations, opens the firewall,
  and registers BOTH the API and the dashboard as auto-start Windows services (via NSSM) that
  restart on failure and survive reboot / logoff. This PC runs the server ONLY - no agent is installed.

.DESCRIPTION
  Run this ELEVATED from the repository root on the server PC after you have copied/cloned the repo there.
  It does NOT install prerequisites (.NET SDK 10, Node 20+, PostgreSQL, NSSM) - it checks for them and
  stops with instructions if any are missing, so nothing is installed silently on your machine.

  Services registered:
    * NISS.Api        -> <InstallDir>\api\NISS.Api.exe            (HTTPS API, port 8443)
    * NISS.Dashboard  -> node .\node_modules\next ... start        (dashboard, port 3000, runs from the repo)

  Idempotent: re-running rebuilds, re-publishes and re-registers the services.

.PARAMETER DbPassword
  Password for the 'niss' PostgreSQL role. Combined with the default host/db/user into the connection string
  unless you pass a full -DbConnection.
.PARAMETER DbConnection
  Full Npgsql connection string (overrides -DbPassword).
.PARAMETER CreateDatabase
  Create the niss_monitor database if it does not exist (needs psql on PATH and a role allowed to CREATE DATABASE).
.PARAMETER ServerDnsName
  Optional extra DNS name to add to the TLS certificate's SANs (the LAN IPs and computer name are always included).
.PARAMETER ApiPort     Default 8443.
.PARAMETER DashPort    Default 3000.
.PARAMETER InstallDir  Where the published API lives. Default C:\NISS.
.PARAMETER ServiceAccount
  Account the services run as. Default 'LocalSystem'. For a domain account pass e.g. 'DOMAIN\svc-niss' and -ServicePassword.
.PARAMETER ServicePassword  Password for -ServiceAccount (not needed for LocalSystem).
.PARAMETER SkipBuild   Reuse the previous publish/build (just re-register + restart services).

.EXAMPLE
  # From the repo root on the server PC, in an elevated PowerShell:
  .\deployment\scripts\Setup-ServerService.ps1 -DbPassword 'strong-postgres-pw' -CreateDatabase
#>
[CmdletBinding()]
param(
    [string]$DbPassword,
    [string]$DbConnection,
    [switch]$CreateDatabase,
    [string]$ServerDnsName,
    [int]$ApiPort = 8443,
    [int]$DashPort = 3000,
    [string]$InstallDir = 'C:\NISS',
    [string]$ServiceAccount = 'LocalSystem',
    [string]$ServicePassword,
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
function Info($m) { Write-Host "[..] $m" -ForegroundColor Cyan }
function Ok($m)   { Write-Host "[ok] $m" -ForegroundColor Green }
function Warn($m) { Write-Host "[!!] $m" -ForegroundColor Yellow }
function Fail($m) { Write-Host "[XX] $m" -ForegroundColor Red; exit 1 }

# ---- 0. elevation + repo root -------------------------------------------------------------------------------------
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltinRole]::Administrator)) {
    Fail 'Run this script from an ELEVATED PowerShell (Run as administrator).'
}
# repo root = two levels up from deployment\scripts
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$api  = Join-Path $root 'server\NISS.Api'
$web  = Join-Path $root 'web\niss-monitor-dashboard'
if (-not (Test-Path (Join-Path $api 'NISS.Api.csproj'))) { Fail "Could not find the API project under $api. Run this from inside the repo." }
if (-not (Test-Path (Join-Path $web 'package.json')))    { Fail "Could not find the dashboard under $web." }
$apiPublish = Join-Path $InstallDir 'api'
$logDir     = Join-Path $InstallDir 'logs'

# ---- 1. prerequisites (checked, never auto-installed) -------------------------------------------------------------
Info 'Checking prerequisites'
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { Fail '.NET SDK 10 not found. Install: winget install Microsoft.DotNet.SDK.10' }
if (-not ((& dotnet --list-sdks) -match '^10\.'))            { Fail ".NET SDK 10.x required. Installed: $((& dotnet --list-sdks) -join '; ')" }
Ok ".NET SDK $(& dotnet --version)"
if (-not (Get-Command node -ErrorAction SilentlyContinue))  { Fail 'Node.js 20+ not found. Install: winget install OpenJS.NodeJS.LTS' }
$nodeMajor = [int]((& node --version).TrimStart('v').Split('.')[0])
if ($nodeMajor -lt 20) { Fail "Node.js 20+ required (found $(& node --version))." }
Ok "Node.js $(& node --version)"
$nssm = (Get-Command nssm -ErrorAction SilentlyContinue)?.Source
if (-not $nssm) {
    Fail @'
NSSM (the service wrapper) is not on PATH. Install it, then re-run this script:
    winget install nssm        (or: choco install nssm, or download from https://nssm.cc)
NSSM lets the .NET API and the Node dashboard run as real, auto-starting Windows services.
'@
}
Ok "NSSM $nssm"
if ($CreateDatabase -and -not (Get-Command psql -ErrorAction SilentlyContinue)) {
    Fail '-CreateDatabase needs psql on PATH (install PostgreSQL client tools, e.g. winget install PostgreSQL.PostgreSQL).'
}

New-Item -ItemType Directory -Force $InstallDir, $logDir | Out-Null

# ---- 2. firewall (idempotent) -------------------------------------------------------------------------------------
Info 'Opening the Windows firewall for the LAN'
foreach ($r in @(@{ Name = 'NISS API'; Port = $ApiPort }, @{ Name = 'NISS Dashboard'; Port = $DashPort })) {
    Get-NetFirewallRule -DisplayName $r.Name -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue
    New-NetFirewallRule -DisplayName $r.Name -Direction Inbound -Protocol TCP -LocalPort $r.Port -Action Allow -Profile Any | Out-Null
    Ok "Inbound TCP $($r.Port) ($($r.Name))"
}

# ---- 3. TLS certificate (self-signed LAN cert, pinned by agents) --------------------------------------------------
$certScript = Join-Path $root 'deployment\certificates\New-NissServerCertificate.ps1'
$localJson  = Join-Path $api 'serversettings.local.json'
if (-not (Test-Path (Join-Path $root 'deployment\certificates\server.pfx'))) {
    Info 'Creating the self-signed LAN certificate'
    $certArgs = @{}
    if ($ServerDnsName) { $certArgs['ExtraName'] = $ServerDnsName }
    & $certScript @certArgs
} else {
    Ok 'Certificate already present (deployment\certificates\server.pfx)'
}
# print the pin the agent installer needs
$pfx = Join-Path $root 'deployment\certificates\server.cer'
if (Test-Path $pfx) {
    $thumb = (Get-FileHash -Algorithm SHA256 $pfx).Hash
    Ok "Agent certificate pin (--thumbprint) is the SHA-256 shown by the cert script above"
}

# ---- 4. connection string + settings written into the publish folder ----------------------------------------------
function Read-Json($p) { if (Test-Path $p) { Get-Content $p -Raw | ConvertFrom-Json } else { $null } }
$base  = Read-Json (Join-Path $api 'serversettings.json')
$local = Read-Json $localJson
if (-not $local) { $local = [pscustomobject]@{} }

if (-not $DbConnection) {
    $existing = $base.Database.ConnectionString
    if ($DbPassword) {
        if ($existing -match 'Password=') { $DbConnection = ($existing -replace 'Password=[^;]*', "Password=$DbPassword") }
        else { $DbConnection = "$existing;Password=$DbPassword" }
    } else {
        $DbConnection = $existing   # assume it already carries the password (or local json does)
    }
}

if ($CreateDatabase) {
    Info 'Ensuring the niss_monitor database exists'
    $env:PGPASSWORD = $DbPassword
    & psql -h localhost -U niss -d postgres -c "SELECT 1 FROM pg_database WHERE datname='niss_monitor'" -tA 2>$null | Out-Null
    & psql -h localhost -U niss -d postgres -c "CREATE DATABASE niss_monitor OWNER niss" 2>$null | Out-Null
    Ok 'Database checked'
}

# ---- 5. build + publish --------------------------------------------------------------------------------------------
if (-not $SkipBuild) {
    Info 'Building the dashboard (npm ci + build)'
    Push-Location $web
    if (Test-Path 'package-lock.json') { & npm ci } else { & npm install }
    if ($LASTEXITCODE -ne 0) { Pop-Location; Fail 'npm install failed.' }
    & npm run build
    if ($LASTEXITCODE -ne 0) { Pop-Location; Fail 'Dashboard build failed.' }
    Pop-Location
    Ok 'Dashboard built'

    Info "Publishing the API (self-contained) -> $apiPublish"
    if (Test-Path $apiPublish) { Remove-Item $apiPublish -Recurse -Force }
    & dotnet publish $api -c Release -r win-x64 --self-contained true -o $apiPublish
    if ($LASTEXITCODE -ne 0) { Fail 'API publish failed.' }
    Ok 'API published'
}

# write serversettings(.local).json into the publish folder with the final connection string + ports + cert
$pubBase  = Join-Path $apiPublish 'serversettings.json'
$pubLocal = Join-Path $apiPublish 'serversettings.local.json'
Copy-Item (Join-Path $api 'serversettings.json') $pubBase -Force
$merged = if (Test-Path $localJson) { Get-Content $localJson -Raw | ConvertFrom-Json } else { [pscustomobject]@{} }
if (-not $merged.PSObject.Properties['Database']) { $merged | Add-Member Database ([pscustomobject]@{}) }
if (-not $merged.PSObject.Properties['Server'])   { $merged | Add-Member Server   ([pscustomobject]@{}) }
if (-not $merged.PSObject.Properties['Dashboard']){ $merged | Add-Member Dashboard([pscustomobject]@{}) }
$merged.Database  | Add-Member ConnectionString $DbConnection -Force
$merged.Database  | Add-Member ApplyMigrationsOnStartup $true -Force
$merged.Server    | Add-Member BindIp '0.0.0.0' -Force
$merged.Server    | Add-Member Port   $ApiPort  -Force
$merged.Dashboard | Add-Member Port   $DashPort -Force
$merged | ConvertTo-Json -Depth 12 | Set-Content $pubLocal -Encoding utf8
Ok 'serversettings.local.json written to the publish folder'

# ---- 6. migrations -------------------------------------------------------------------------------------------------
$apiExe = Join-Path $apiPublish 'NISS.Api.exe'
if (-not (Test-Path $apiExe)) { Fail "Published API exe not found at $apiExe." }
Info 'Applying database migrations'
& $apiExe --migrate
if ($LASTEXITCODE -ne 0) { Fail 'Migrations failed - check the DB connection string / PostgreSQL is running.' }
Ok 'Migrations applied'

# ---- 7. register the two Windows services via NSSM -----------------------------------------------------------------
function Register-NissService($name, $app, $argline, $workdir) {
    # remove any previous registration so re-runs are clean
    if (Get-Service $name -ErrorAction SilentlyContinue) {
        & nssm stop   $name | Out-Null
        & nssm remove $name confirm | Out-Null
        Start-Sleep -Milliseconds 500
    }
    & nssm install $name $app $argline | Out-Null
    & nssm set $name AppDirectory   $workdir | Out-Null
    & nssm set $name Start          SERVICE_AUTO_START | Out-Null
    & nssm set $name AppStdout      (Join-Path $logDir "$name.out.log") | Out-Null
    & nssm set $name AppStderr      (Join-Path $logDir "$name.err.log") | Out-Null
    & nssm set $name AppRotateFiles 1 | Out-Null
    & nssm set $name AppRotateBytes 10485760 | Out-Null
    & nssm set $name AppExit Default Restart | Out-Null      # auto-restart on crash
    & nssm set $name AppRestartDelay 5000 | Out-Null
    & nssm set $name DisplayName    "DeskTime - $name" | Out-Null
    if ($ServiceAccount -and $ServiceAccount -ne 'LocalSystem') {
        & nssm set $name ObjectName $ServiceAccount $ServicePassword | Out-Null
    }
}

Info 'Registering the API service (NISS.Api)'
Register-NissService 'NISS.Api' $apiExe '' $apiPublish

Info 'Registering the dashboard service (NISS.Dashboard)'
# run Next directly under node so the service controls a single, well-defined process
$nodeExe = (Get-Command node).Source
$nextBin = Join-Path $web 'node_modules\next\dist\bin\next'
if (-not (Test-Path $nextBin)) { Fail "Next.js not found at $nextBin - did 'npm ci' run? Re-run without -SkipBuild." }
Register-NissService 'NISS.Dashboard' $nodeExe "`"$nextBin`" start -H 0.0.0.0 -p $DashPort" $web

# ---- 8. start + health check ---------------------------------------------------------------------------------------
Info 'Starting services'
& nssm start NISS.Api | Out-Null
& nssm start NISS.Dashboard | Out-Null
Start-Sleep -Seconds 6

[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
if ($PSVersionTable.PSVersion.Major -lt 6 -and -not ('NissTrustAll2' -as [type])) {
    Add-Type @'
using System.Net; using System.Security.Cryptography.X509Certificates;
public class NissTrustAll2 : ICertificatePolicy { public bool CheckValidationResult(ServicePoint sp, X509Certificate c, WebRequest r, int p) { return true; } }
'@
    [Net.ServicePointManager]::CertificatePolicy = New-Object NissTrustAll2
}
function Test-Http($url) {
    try {
        if ($PSVersionTable.PSVersion.Major -ge 6) { return (Invoke-WebRequest $url -UseBasicParsing -SkipCertificateCheck -TimeoutSec 5).StatusCode }
        return (Invoke-WebRequest $url -UseBasicParsing -TimeoutSec 5).StatusCode
    } catch { return $null }
}
$ip = @(Get-NetIPAddress -AddressFamily IPv4 | Where-Object { $_.IPAddress -notlike '169.254.*' -and $_.IPAddress -ne '127.0.0.1' } |
         Select-Object -First 1 -ExpandProperty IPAddress)
$apiHealth = Test-Http "https://localhost:$ApiPort/api/v1/health"
$dashCode  = Test-Http "http://localhost:$DashPort"
if ($apiHealth) { Ok "API healthy  : https://$ip`:$ApiPort/api/v1/health" } else { Warn "API not healthy yet - see $logDir\NISS.Api.err.log" }
if ($dashCode)  { Ok "Dashboard up  : http://$ip`:$DashPort" }               else { Warn "Dashboard not up yet - see $logDir\NISS.Dashboard.err.log" }

Write-Host ''
Ok  'Setup complete. Both services are set to start automatically on boot.'
Write-Host "  Dashboard (open from any LAN PC): http://$ip`:$DashPort" -ForegroundColor White
Write-Host "  First login: user 'admin' - the one-time password was printed on the API's first start (see $logDir\NISS.Api.out.log)." -ForegroundColor White
Write-Host "  Manage: services.msc  ->  'DeskTime - NISS.Api' and 'DeskTime - NISS.Dashboard'" -ForegroundColor White
Write-Host "  Stop/remove: nssm stop NISS.Api ; nssm remove NISS.Api confirm   (same for NISS.Dashboard)" -ForegroundColor White
Write-Host "  NOTE: the dashboard service runs from this repo folder - do not move or delete $web." -ForegroundColor Yellow
