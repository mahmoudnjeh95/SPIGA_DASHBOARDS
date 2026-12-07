<#
.SYNOPSIS
  Backs up the SPIGA databases, verifies each backup, and only then deletes
  the older ones.

.DESCRIPTION
  Run every 6 hours by the scheduled task that Install-SpigaBackup.ps1
  registers. For each database:

    1. BACKUP DATABASE ... WITH CHECKSUM to a new timestamped file
       (spiga_suivi_20261206_060000.bak). Compressed when the edition allows
       it (not on Express).
    2. RESTORE VERIFYONLY ... WITH CHECKSUM: SQL Server reads the whole file
       back and checks every page checksum.
    3. SHA-256 of the file, written beside it (.bak.sha256).
    4. Optional copy to -CopyTo (network share, NAS), whose SHA-256 must
       match the original.
    5. Only when 1-3 succeeded: the older backups of that database are
       deleted, keeping the newest -Keep files plus the newest file of each
       of the last -KeepDaily days. (Same rule on -CopyTo, only when the copy
       matched.)

  A failed or corrupt backup is deleted, the older backups are left
  untouched, and the run ends with exit code 1, an error in the Windows
  Application log (source SpigaBackup) and in last_status.json.

  Windows authentication: the account running the script needs
  db_backupoperator in each database and CREATE ANY DATABASE on the server
  (RESTORE VERIFYONLY requires it). Install-SpigaBackup.ps1 grants both.

.EXAMPLE
  .\Backup-SpigaDatabases.ps1 -CopyTo \\NAS\spiga-backups
#>
[CmdletBinding()]
param(
    [string]$SqlInstance = '.\SQLEXPRESS',
    # Comma-separated works too (the scheduled task passes one string).
    [string[]]$Databases = @('spiga_suivi', 'stats'),
    [string]$BackupFolder = 'C:\SpigaBackups',
    # Newest backups kept per database (4 = the last 24 hours at one every 6 h).
    [ValidateRange(1, 1000)][int]$Keep = 4,
    # Also keep the newest backup of each of the last N days (0 = off).
    [ValidateRange(0, 3650)][int]$KeepDaily = 7,
    # Optional second copy off the server: \\server\share\folder.
    [string]$CopyTo = '',
    # First refresh the local copy of the Stiavelli database (stats, on another
    # PC where the SPIGA login can only read) with Copy-StatsDatabase.ps1, then
    # back up that copy like the others. Add its name to -Databases.
    [switch]$CopyStats,
    [string]$StatsCopyDatabase = 'stats_copy',
    [int]$TimeoutSeconds = 3600
)

Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

$Databases = @($Databases | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })

New-Item -ItemType Directory -Force -Path $BackupFolder | Out-Null
$logFolder = Join-Path $BackupFolder 'logs'
New-Item -ItemType Directory -Force -Path $logFolder | Out-Null
$logFile = Join-Path $logFolder ('backup_{0}.log' -f (Get-Date -Format 'yyyyMM'))

function Write-Log([string]$Message, [string]$Level = 'INFO') {
    $line = '{0} [{1}] {2}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Level, $Message
    Add-Content -Path $logFile -Value $line -Encoding UTF8
    Write-Host $line
}

function Write-Event([string]$Message, [string]$Type) {
    try {
        if ([System.Diagnostics.EventLog]::SourceExists('SpigaBackup')) {
            Write-EventLog -LogName Application -Source SpigaBackup -EventId $(if ($Type -eq 'Error') { 1001 } else { 1000 }) -EntryType $Type -Message $Message
        }
    } catch { }   # the event log is a bonus; the log file is the record
}

# -Scalar returns the first value; otherwise ExecuteNonQuery, which reads the
# whole reply, so an error BACKUP / RESTORE raises after its progress
# messages is never missed.
function Invoke-Sql([string]$Sql, [switch]$Scalar) {
    $cn = New-Object System.Data.SqlClient.SqlConnection "Server=$SqlInstance;Database=master;Integrated Security=True;Application Name=SpigaBackup"
    $cn.Open()
    try {
        $cmd = $cn.CreateCommand()
        $cmd.CommandText = $Sql
        $cmd.CommandTimeout = $TimeoutSeconds
        if ($Scalar) { return $cmd.ExecuteScalar() }
        $cmd.ExecuteNonQuery() | Out-Null
    } finally { $cn.Dispose() }
}

function Quote-Name([string]$Name) { '[' + $Name.Replace(']', ']]') + ']' }
function Quote-String([string]$Text) { "N'" + $Text.Replace("'", "''") + "'" }

function Get-Sha256([string]$Path) { (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant() }

function Remove-Backup([string]$Path) {
    Remove-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath "$Path.sha256" -Force -ErrorAction SilentlyContinue
}

# Deletes the older backups of one database in one folder: keeps the newest
# $Keep, plus the newest of each of the last $KeepDaily days. Only files named
# exactly <db>_yyyyMMdd_HHmmss.bak are touched.
function Remove-OldBackups([string]$Folder, [string]$Database) {
    $pattern = '^' + [regex]::Escape($Database) + '_(\d{8})_\d{6}\.bak$'
    $files = @(Get-ChildItem -LiteralPath $Folder -File | Where-Object { $_.Name -match $pattern } | Sort-Object Name -Descending)
    $keepNames = @{}
    $files | Select-Object -First $Keep | ForEach-Object { $keepNames[$_.Name] = $true }
    if ($KeepDaily -gt 0) {
        $oldestDay = (Get-Date).Date.AddDays(-($KeepDaily - 1)).ToString('yyyyMMdd')
        $seenDays = @{}
        foreach ($f in $files) {
            $day = [regex]::Match($f.Name, $pattern).Groups[1].Value
            if ($day -ge $oldestDay -and -not $seenDays.ContainsKey($day)) {
                $seenDays[$day] = $true
                $keepNames[$f.Name] = $true
            }
        }
    }
    foreach ($f in $files) {
        if (-not $keepNames.ContainsKey($f.Name)) {
            Remove-Backup $f.FullName
            Write-Log "  deleted old backup $($f.FullName)"
        }
    }
}

Write-Log "=== Backup run on $SqlInstance : $($Databases -join ', ') ==="

$results = @()
$failed = 0

try {
    $edition = [string](Invoke-Sql -Scalar "SELECT CAST(SERVERPROPERTY('Edition') AS nvarchar(128))")
} catch {
    Write-Log "Cannot connect to $SqlInstance : $($_.Exception.Message)" 'ERROR'
    Write-Event "SPIGA backup: cannot connect to $SqlInstance. $($_.Exception.Message)" 'Error'
    $edition = $null
}
# Backup compression: Standard, Enterprise, Developer. Not Express or Web.
$compression = if ($edition -match 'Enterprise|Standard|Developer') { ', COMPRESSION' } else { '' }
if ($edition) { Write-Log "Edition: $edition$(if ($compression) { ' (compressed backups)' } else { ' (no backup compression)' })" }

# Refresh the copy of stats. If it fails, the previous copy is kept but not
# backed up again: the older backups of it stay, and the run is reported failed.
$copyError = $null
if ($CopyStats -and $edition) {
    try {
        & (Join-Path $PSScriptRoot 'Copy-StatsDatabase.ps1') -SqlInstance $SqlInstance -TargetDatabase $StatsCopyDatabase -LogFile $logFile
        if ($LASTEXITCODE -ne 0) { $copyError = 'copy of stats failed (see the log)' }
    } catch {
        $copyError = "copy of stats failed: $($_.Exception.Message)"
        Write-Log "[copy] FAILED: $($_.Exception.Message)" 'ERROR'
    }
}

foreach ($db in $Databases) {
    if ($copyError -and $db -eq $StatsCopyDatabase) {
        $results += [ordered]@{ database = $db; ok = $false; file = $null; sizeMB = $null; sha256 = $null; copied = $null; error = $copyError }
        $failed++
        Write-Log "[$db] not backed up: $copyError ; older backups kept" 'ERROR'
        continue
    }
    $result = [ordered]@{ database = $db; ok = $false; file = $null; sizeMB = $null; sha256 = $null; copied = $null; error = $null }
    $results += $result
    if (-not $edition) { $result.error = 'no connection'; $failed++; continue }

    $stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
    $file = Join-Path $BackupFolder "${db}_$stamp.bak"
    $result.file = $file
    $started = Get-Date
    try {
        Write-Log "[$db] backup to $file"
        Invoke-Sql ("BACKUP DATABASE {0} TO DISK = {1} WITH CHECKSUM, INIT, FORMAT, NAME = {2}{3}" -f `
            (Quote-Name $db), (Quote-String $file), (Quote-String "SPIGA $db $stamp"), $compression) | Out-Null

        Write-Log "[$db] verifying (RESTORE VERIFYONLY WITH CHECKSUM)"
        Invoke-Sql ("RESTORE VERIFYONLY FROM DISK = {0} WITH CHECKSUM" -f (Quote-String $file)) | Out-Null

        # SQL Server wrote the file under its own account; if this account
        # cannot read it, the hash fails and the backup counts as failed.
        $hash = Get-Sha256 $file
        Set-Content -LiteralPath "$file.sha256" -Value "$hash  $(Split-Path $file -Leaf)" -Encoding ASCII
        $result.sha256 = $hash
        $result.sizeMB = [math]::Round((Get-Item -LiteralPath $file).Length / 1MB, 1)
        $result.ok = $true
        Write-Log ("[$db] OK, {0} MB in {1:n0} s, sha256 {2}" -f $result.sizeMB, ((Get-Date) - $started).TotalSeconds, $hash)
    } catch {
        $failed++
        $result.error = $_.Exception.Message
        Write-Log "[$db] FAILED: $($_.Exception.Message)" 'ERROR'
        Write-Log "[$db] older backups kept, failed file removed" 'ERROR'
        Remove-Backup $file
        continue
    }

    # Off-server copy: its hash must match, or it is removed and the run fails.
    if ($CopyTo) {
        $result.copied = $false
        $target = $null
        try {
            # New-Item -Force fails on a share root (\\server\share) in
            # Windows PowerShell 5.1, even when the share is there.
            if (-not (Test-Path -LiteralPath $CopyTo)) { New-Item -ItemType Directory -Path $CopyTo | Out-Null }
            $target = Join-Path $CopyTo (Split-Path $file -Leaf)
            Copy-Item -LiteralPath $file -Destination $target -Force
            Copy-Item -LiteralPath "$file.sha256" -Destination "$target.sha256" -Force
            if ((Get-Sha256 $target) -ne $result.sha256) { throw "SHA-256 of the copy does not match" }
            $result.copied = $true
            Write-Log "[$db] copied to $target (sha256 matches)"
            Remove-OldBackups $CopyTo $db
        } catch {
            $failed++
            $result.error = "copy to ${CopyTo}: $($_.Exception.Message)"
            Write-Log "[$db] copy FAILED: $($_.Exception.Message)" 'ERROR'
            if ($target) { Remove-Backup $target }
        }
    }

    # The new local backup is verified: the older local ones can go.
    try { Remove-OldBackups $BackupFolder $db }
    catch { Write-Log "[$db] cleaning old backups failed: $($_.Exception.Message)" 'WARN' }
}

$status = [ordered]@{
    finished = (Get-Date).ToString('s')
    instance = $SqlInstance
    ok = ($failed -eq 0)
    databases = $results
}
$status | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $BackupFolder 'last_status.json') -Encoding UTF8
# The last successful run, kept apart so a failure does not hide when it was.
if ($failed -eq 0) { $status | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $BackupFolder 'last_success.json') -Encoding UTF8 }

# Logs older than a year
Get-ChildItem -LiteralPath $logFolder -Filter 'backup_*.log' | Where-Object { $_.LastWriteTime -lt (Get-Date).AddYears(-1) } | Remove-Item -Force

if ($failed -eq 0) {
    Write-Log '=== Done, all backups verified ==='
    Write-Event "SPIGA backup OK: $($Databases -join ', ')" 'Information'
    exit 0
}
$summary = ($results | Where-Object { $_.error } | ForEach-Object { "$($_.database): $($_.error)" }) -join "`n"
Write-Log "=== Done with $failed error(s) ===" 'ERROR'
Write-Event "SPIGA backup FAILED ($failed error(s)). Older backups were kept.`n$summary`nLog: $logFile" 'Error'
exit 1
