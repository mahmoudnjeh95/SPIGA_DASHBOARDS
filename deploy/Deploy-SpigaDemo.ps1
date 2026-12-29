<#
.SYNOPSIS
  Installs or updates the demonstration site (simulated data) at /demo, beside the
  live SPIGA site. Safe to run again. -Remove takes it away.

.DESCRIPTION
  Run by .github/workflows/deploy-demo.yml on the plant server, or by hand as
  Administrator:

    .\Deploy-SpigaDemo.ps1 -PackagePath C:\temp\spiga-demo
    .\Deploy-SpigaDemo.ps1 -Remove

  What it creates, and all that it ever changes or deletes:
    - the app pool SpigaWebDemo (No Managed Code, its own identity, 64-bit);
    - the IIS application /demo under the live site;
    - C:\inetpub\SpigaWebDemo (the program) and its copy "-previous";
    - C:\ProgramData\SPIGA-Demo (its SQLite databases, keys and settings).
  The live site's bindings, app pool, folder, settings, keys and databases are only
  read: http://localhost/health must answer 200 before anything starts and again at
  the end. The demonstration has no SQL Server connection, and it refuses to start
  if one is given to it.

  web.config: the live site's one applies to its child applications too, unless its
  settings sit in <location inheritInChildApplications="false">, which "dotnet publish"
  writes. The script checks that, without changing the file, and also makes the demo's
  own web.config remove an inherited handler before adding its own: both are safe.

  On a failure: a first installation is taken away; an update puts the previous
  program back.
#>
[CmdletBinding(DefaultParameterSetName = 'Deploy')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Deploy')] [string] $PackagePath,
    [Parameter(Mandatory, ParameterSetName = 'Remove')] [switch] $Remove,
    [string] $LiveSite = 'SpigaWeb',
    [string] $LiveHealthUrl = 'http://localhost/health',
    [string] $AppName = 'demo',
    [string] $AppPool = 'SpigaWebDemo',
    [string] $SitePath = 'C:\inetpub\SpigaWebDemo',
    [string] $DataPath = (Join-Path $env:ProgramData 'SPIGA-Demo'),
    [string] $DemoUrl = 'http://localhost/demo',
    # The first start unpacks the databases.
    [int] $HealthTimeoutSeconds = 180
)

$ErrorActionPreference = 'Stop'
Import-Module WebAdministration

$Marker = 'spiga-demo.marker'      # in every folder made here: nothing else is ever deleted
$previous = "$($SitePath.TrimEnd('\'))-previous"
$appPath = "IIS:\Sites\$LiveSite\$AppName"
$poolPath = "IIS:\AppPools\$AppPool"

function Write-Step([string] $text) { Write-Host "==> $text" -ForegroundColor Cyan }

function Get-Status([string] $url) {
    try { return [int](Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 15).StatusCode }
    catch { if ($_.Exception.Response) { return [int]$_.Exception.Response.StatusCode } else { return 0 } }
}

function Wait-Ok([string] $url, [int] $seconds) {
    $deadline = (Get-Date).AddSeconds($seconds)
    do {
        $status = Get-Status $url
        if ($status -eq 200) { return $true }
        Write-Host "   $url : $status"
        Start-Sleep -Seconds 3
    } while ((Get-Date) -lt $deadline)
    return $false
}

function Get-Full([string] $path) { [IO.Path]::GetFullPath([Environment]::ExpandEnvironmentVariables($path)).TrimEnd('\') }

function Test-Overlap([string] $a, [string] $b) {
    $a = "$(Get-Full $a)\"; $b = "$(Get-Full $b)\"
    return $a.StartsWith($b, 'OrdinalIgnoreCase') -or $b.StartsWith($a, 'OrdinalIgnoreCase')
}

function New-DemoFolder([string] $path) {
    if ((Test-Path $path) -and -not (Test-Path (Join-Path $path $Marker)) -and (Get-ChildItem $path -Force | Select-Object -First 1)) {
        throw "$path exists and was not made by this script: nothing changed. Choose another folder."
    }
    New-Item -ItemType Directory -Force -Path $path | Out-Null
    Set-Content -Path (Join-Path $path $Marker) -Value 'Made by Deploy-SpigaDemo.ps1, which may delete this folder.' -Encoding ASCII
}

function Remove-DemoFolder([string] $path) {
    if (-not (Test-Path $path)) { return }
    if (-not (Test-Path (Join-Path $path $Marker))) { Write-Warning "$path was not made by this script: left in place."; return }
    Remove-Item $path -Recurse -Force
}

function Copy-Program([string] $from, [string] $to) {
    & robocopy $from $to /MIR /R:3 /W:2 /NP /NFL /NDL /NJH /XF $Marker /XD logs | Out-Host
    if ($LASTEXITCODE -ge 8) { throw "robocopy $from -> $to failed (exit $LASTEXITCODE)" }
    $global:LASTEXITCODE = 0
}

function Grant-Folder([string] $path, [string] $right) {
    # The account of a new app pool can take a moment to be known to Windows.
    for ($i = 0; $i -lt 10; $i++) {
        & icacls $path /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "IIS AppPool\$($AppPool):(OI)(CI)$right" | Out-Null
        if ($LASTEXITCODE -eq 0) { break }
        Start-Sleep -Seconds 2
    }
    if ($LASTEXITCODE -ne 0) { throw "icacls $path failed (exit $LASTEXITCODE)" }
}

function Stop-DemoPool {
    if (-not (Test-Path $poolPath)) { return }
    if ((Get-WebAppPoolState -Name $AppPool).Value -ne 'Stopped') { Stop-WebAppPool -Name $AppPool }
    for ($i = 0; $i -lt 30 -and (Get-WebAppPoolState -Name $AppPool).Value -ne 'Stopped'; $i++) { Start-Sleep -Seconds 1 }
    Start-Sleep -Seconds 2         # the files are released just after
}

function Start-DemoPool {
    if ((Get-WebAppPoolState -Name $AppPool).Value -ne 'Started') { Start-WebAppPool -Name $AppPool }
}

function Remove-Demo {
    Stop-DemoPool
    $app = Get-WebApplication -Site $LiveSite -Name $AppName
    if ($app -and $app.applicationPool -eq $AppPool) { Remove-WebApplication -Site $LiveSite -Name $AppName }
    if (Test-Path $poolPath) { Remove-WebAppPool -Name $AppPool }
    Remove-DemoFolder $SitePath
    Remove-DemoFolder $previous
    Remove-DemoFolder $DataPath
}

# Why the demonstration did not start: what Windows and the demonstration itself
# wrote about it. Only the events that name its own folder or code: the logs of
# the workflow are public, and the live site has events too.
function Show-Reason([datetime] $since) {
    Write-Step 'What the demonstration reported'
    try {
        Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = $since } -ErrorAction Stop |
            Where-Object { $_.Level -in 1, 2, 3 } |
            ForEach-Object { "[$($_.ProviderName)] $($_.Message) $(@($_.Properties | ForEach-Object Value) -join ' ')" } |
            Where-Object { $_ -like "*$SitePath*" -or $_ -like '*DemoPlayer*' } | Select-Object -First 4 |
            ForEach-Object { Write-Host $_.Substring(0, [Math]::Min(4000, $_.Length)) }
    } catch { Write-Host "   event log: $($_.Exception.Message)" }
    $log = Join-Path $DataPath 'settings\logs\connection.log'
    if (Test-Path $log) { Get-Content $log -Tail 20 | ForEach-Object { Write-Host "   $_" } }
}

# ---------- checks: nothing is changed before they all pass ----------

$live = Get-Website | Where-Object Name -eq $LiveSite
if (-not $live) { throw "IIS site '$LiveSite' does not exist" }
if ($AppPool -eq $live.applicationPool) { throw "The demonstration needs an app pool of its own, not '$AppPool'" }
if (-not $AppName -or $AppName -match '[\\/]') { throw "AppName: one plain name" }
$livePath = Get-Full $live.physicalPath
foreach ($mine in $SitePath, $previous, $DataPath) {
    foreach ($theirs in $livePath, "$livePath-releases", (Join-Path $env:ProgramData 'SPIGA')) {
        if (Test-Overlap $mine $theirs) { throw "$mine overlaps $theirs, which belongs to the live site" }
    }
}
if (Test-Overlap $SitePath $DataPath) { throw 'DataPath must be outside SitePath: the program folder is replaced at each update' }
$existing = Get-WebApplication -Site $LiveSite -Name $AppName
if ($existing -and $existing.applicationPool -ne $AppPool) { throw "/$AppName already exists with the app pool '$($existing.applicationPool)': not made by this script" }
if (Test-Path (Join-Path $livePath $AppName)) { throw "The live site has a folder named '$AppName'" }

if ($Remove) {
    Write-Step "Removing /$AppName"
    Remove-Demo
    if (-not (Wait-Ok $LiveHealthUrl 60)) { throw "The live site does not answer 200 at $LiveHealthUrl" }
    Write-Step 'Removed; the live site answers'
    return
}

foreach ($file in 'Spiga.Web.dll', 'web.config', 'demo-data.zip') {
    if (-not (Test-Path (Join-Path $PackagePath $file))) { throw "No $file in $PackagePath" }
}
if (-not (Wait-Ok $LiveHealthUrl 15)) { throw "The live site does not answer 200 at $LiveHealthUrl : the demonstration is not deployed on top of a problem" }
$liveConfig = Join-Path $livePath 'web.config'
if ((Test-Path $liveConfig) -and -not (Select-String -Path $liveConfig -Pattern 'inheritInChildApplications="false"' -Quiet)) {
    Write-Warning "$liveConfig applies to child applications; the demo's own web.config overrides its handler."
}
if (Test-Path (Join-Path $PackagePath 'version.txt')) { Get-Content (Join-Path $PackagePath 'version.txt') | ForEach-Object { Write-Host "   $_" } }

$first = -not $existing
$kept = $false
$touched = $false
$began = Get-Date
try {
    Write-Step 'Folders'
    $touched = $true
    New-DemoFolder $SitePath
    New-DemoFolder $DataPath

    Write-Step "App pool $AppPool"
    Stop-DemoPool
    if (-not (Test-Path $poolPath)) { New-WebAppPool -Name $AppPool | Out-Null }
    Set-ItemProperty $poolPath -Name managedRuntimeVersion -Value ''
    Set-ItemProperty $poolPath -Name enable32BitAppOnWin64 -Value $false
    Set-ItemProperty $poolPath -Name processModel.identityType -Value 4      # ApplicationPoolIdentity
    # Ready at once when somebody opens it, even after hours without a visitor.
    Set-ItemProperty $poolPath -Name startMode -Value 'AlwaysRunning'
    Set-ItemProperty $poolPath -Name processModel.idleTimeout -Value ([TimeSpan]::Zero)

    if (Test-Path (Join-Path $SitePath 'Spiga.Web.dll')) {
        New-DemoFolder $previous
        Copy-Program $SitePath $previous
        $kept = $true
    }

    Write-Step "Program to $SitePath"
    Copy-Program $PackagePath $SitePath
    @{ Spiga = @{ Demo = @{ Enabled = $true; DataFolder = (Get-Full $DataPath) } } } | ConvertTo-Json -Depth 5 |
        Set-Content -Path (Join-Path $SitePath 'appsettings.Production.json') -Encoding UTF8
    [xml] $config = Get-Content (Join-Path $SitePath 'web.config') -Raw
    foreach ($add in @($config.SelectNodes("//handlers/add[@name='aspNetCore']"))) {
        if (-not $add.ParentNode.SelectSingleNode("remove[@name='aspNetCore']")) {
            $node = $config.CreateElement('remove')
            $node.SetAttribute('name', 'aspNetCore')
            $add.ParentNode.InsertBefore($node, $add) | Out-Null
        }
    }
    $config.Save((Join-Path $SitePath 'web.config'))

    # The program is read only for the demonstration itself; it writes in its data only.
    Grant-Folder $SitePath 'RX'
    Grant-Folder $DataPath 'M'

    Write-Step "IIS application /$AppName"
    if ($first) { New-WebApplication -Site $LiveSite -Name $AppName -PhysicalPath $SitePath -ApplicationPool $AppPool | Out-Null }
    else { Set-ItemProperty $appPath -Name physicalPath -Value $SitePath }
    Start-DemoPool

    Write-Step "Health check $DemoUrl/health"
    if (-not (Wait-Ok "$DemoUrl/health" $HealthTimeoutSeconds)) { throw "The demonstration does not answer after $HealthTimeoutSeconds s" }
    # Really the demonstration, under its own path, and not a page of the live site.
    $page = (Invoke-WebRequest -Uri "$DemoUrl/" -UseBasicParsing -TimeoutSec 30).Content
    if ($page -notmatch "<base href=`"/$AppName/`"") { throw "$DemoUrl/ is not served under /$AppName/" }
    if (-not (Test-Path (Join-Path $DataPath 'stamp.txt'))) { throw "No demonstration data in $DataPath" }

    Write-Step "The live site, $LiveHealthUrl"
    if (-not (Wait-Ok $LiveHealthUrl 60)) { throw "The live site does not answer 200 at $LiveHealthUrl" }
    Write-Step 'Deployed'
}
catch {
    Write-Host "DEPLOY FAILED: $($_.Exception.Message)" -ForegroundColor Red
    if ($touched) { Show-Reason $began }
    if ($touched -and $first) {
        Write-Step 'Taking away what was created'
        Remove-Demo
    }
    elseif ($kept) {
        Write-Step 'Putting the previous demonstration back'
        Stop-DemoPool
        Copy-Program $previous $SitePath
        Start-DemoPool
        if (-not (Wait-Ok "$DemoUrl/health" $HealthTimeoutSeconds)) { Write-Warning 'The previous demonstration does not answer either.' }
    }
    Write-Host "Live site: $LiveHealthUrl answers $(Get-Status $LiveHealthUrl)"
    throw
}
