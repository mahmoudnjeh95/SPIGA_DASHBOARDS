<#
.SYNOPSIS
  Restores a SPIGA backup made by Backup-SpigaDatabases.ps1.

.DESCRIPTION
  Checks the file first (SHA-256 against its .sha256, then RESTORE
  VERIFYONLY WITH CHECKSUM), then restores it, the data and log files put
  in the server's default folders under the target database's name.

  Test a backup without touching anything: restore it under another name,
  with -Check (DBCC CHECKDB), then drop that database:
      .\Restore-SpigaDatabase.ps1 -BackupFile C:\SpigaBackups\spiga_suivi_20261206_060000.bak `
          -Database spiga_suivi_restoretest -Check -DropAfter

  Replace the live database (the PCs are disconnected while it runs):
      .\Restore-SpigaDatabase.ps1 -BackupFile ... -Database spiga_suivi -Replace

  Run in an elevated PowerShell with a Windows account that is sysadmin on
  the SQL Server.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BackupFile,
    [Parameter(Mandatory)][string]$Database,
    [string]$SqlInstance = '.\SQLEXPRESS',
    # Needed to overwrite a database that exists.
    [switch]$Replace,
    # DBCC CHECKDB on the restored database.
    [switch]$Check,
    # Drop the restored database at the end (restore test).
    [switch]$DropAfter
)

Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

function Write-Step([string]$Text) { Write-Host "==> $Text" -ForegroundColor Cyan }
function Quote-Name([string]$Name) { '[' + $Name.Replace(']', ']]') + ']' }
function Quote-String([string]$Text) { "N'" + $Text.Replace("'", "''") + "'" }

function Invoke-SqlTable([string]$Sql) {
    $cn = New-Object System.Data.SqlClient.SqlConnection "Server=$SqlInstance;Database=master;Integrated Security=True;Application Name=SpigaRestore"
    $cn.Open()
    try {
        $cmd = $cn.CreateCommand(); $cmd.CommandText = $Sql; $cmd.CommandTimeout = 0
        $table = New-Object System.Data.DataTable
        $reader = $cmd.ExecuteReader()
        try { $table.Load($reader) } finally { $reader.Dispose() }
        return , $table
    } finally { $cn.Dispose() }
}
function Invoke-Sql([string]$Sql) {
    $cn = New-Object System.Data.SqlClient.SqlConnection "Server=$SqlInstance;Database=master;Integrated Security=True;Application Name=SpigaRestore"
    $cn.add_InfoMessage({ param($s, $e) if ($e.Message -notmatch '^\s*$') { Write-Host "    $($e.Message)" } })
    $cn.Open()
    try {
        $cmd = $cn.CreateCommand(); $cmd.CommandText = $Sql; $cmd.CommandTimeout = 0
        $cmd.ExecuteNonQuery() | Out-Null
    } finally { $cn.Dispose() }
}

$BackupFile = (Resolve-Path -LiteralPath $BackupFile).Path
$qFile = Quote-String $BackupFile
$qDb = Quote-Name $Database

# 1. File checks
$hashFile = "$BackupFile.sha256"
if (Test-Path -LiteralPath $hashFile) {
    Write-Step 'SHA-256'
    $expected = ((Get-Content -LiteralPath $hashFile -TotalCount 1) -split '\s+')[0].ToLowerInvariant()
    $actual = (Get-FileHash -Algorithm SHA256 -LiteralPath $BackupFile).Hash.ToLowerInvariant()
    if ($expected -ne $actual) { throw "SHA-256 does not match $hashFile : the file is damaged, take another backup" }
    Write-Host '    matches'
} else {
    Write-Warning "No $hashFile : SHA-256 not checked"
}
Write-Step 'RESTORE VERIFYONLY WITH CHECKSUM'
Invoke-Sql "RESTORE VERIFYONLY FROM DISK = $qFile WITH CHECKSUM"

# 2. Target
$exists = (Invoke-SqlTable "SELECT DB_ID($(Quote-String $Database)) AS id").Rows[0].id -isnot [DBNull]
if ($exists -and $DropAfter) { throw "-DropAfter is for a restore test under a new name; $Database exists already." }
if ($exists -and -not $Replace) { throw "Database $Database exists. Add -Replace to overwrite it, or restore under another name." }

$paths = (Invoke-SqlTable "SELECT CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(260)) AS d, CAST(SERVERPROPERTY('InstanceDefaultLogPath') AS nvarchar(260)) AS l").Rows[0]
$moves = @()
$n = 0
foreach ($f in (Invoke-SqlTable "RESTORE FILELISTONLY FROM DISK = $qFile").Rows) {
    $folder = if ($f.Type -eq 'L') { $paths.l } else { $paths.d }
    $ext = if ($f.Type -eq 'L') { '.ldf' } elseif ($n -eq 0) { '.mdf' } else { ".ndf" }
    $suffix = if ($f.Type -eq 'L') { '_log' } elseif ($n -eq 0) { '' } else { "_$n" }
    if ($f.Type -ne 'L') { $n++ }
    $moves += "MOVE $(Quote-String $f.LogicalName) TO $(Quote-String (Join-Path $folder "$Database$suffix$ext"))"
}

# 3. Restore
Write-Step "Restoring $Database on $SqlInstance"
if ($exists) { Invoke-Sql "ALTER DATABASE $qDb SET SINGLE_USER WITH ROLLBACK IMMEDIATE" }
try {
    Invoke-Sql ("RESTORE DATABASE $qDb FROM DISK = $qFile WITH CHECKSUM, RECOVERY, STATS = 10, " + ($moves -join ', ') + $(if ($Replace) { ', REPLACE' } else { '' }))
} finally {
    if ($exists) { try { Invoke-Sql "ALTER DATABASE $qDb SET MULTI_USER" } catch { Write-Warning $_.Exception.Message } }
}
Write-Host '    restored' -ForegroundColor Green

# 4. Optional checks
if ($Check) {
    Write-Step "DBCC CHECKDB ($Database)"
    Invoke-Sql "DBCC CHECKDB ($qDb) WITH NO_INFOMSGS, ALL_ERRORMSGS"
    Write-Host '    no consistency error' -ForegroundColor Green
}
if ($DropAfter) {
    Write-Step "Dropping $Database"
    Invoke-Sql "ALTER DATABASE $qDb SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE $qDb"
}
