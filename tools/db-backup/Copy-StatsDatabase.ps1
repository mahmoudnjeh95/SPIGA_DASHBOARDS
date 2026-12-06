<#
.SYNOPSIS
  Copies the tables of the Stiavelli database (stats, on another PC) into a
  local database (stats_copy), so that Backup-SpigaDatabases.ps1 can back it
  up like the others.

.DESCRIPTION
  The stats database lives on the Stiavelli PC, where the SPIGA login can only
  read (db_datareader): it cannot run BACKUP DATABASE there. This script uses
  that read access instead:

    1. reads the connection string of stats from the site's
       appsettings.Production.json (server-only, never in git);
    2. creates a new local database <Target>_new on -SqlInstance;
    3. for each table of stats: creates it with the same columns, identity
       and primary key, and copies every row (SqlBulkCopy, identity values
       kept);
    4. checks each table: the rows copied must lie between the source's row
       count just before and just after the copy (the machines keep writing);
    5. only if every table succeeded: drops the previous <Target> and renames
       <Target>_new to <Target>. On a failure the previous copy is untouched
       and the script exits with code 1.

  Not copied (the read-only login cannot see or does not need them): views,
  procedures and triggers whose text is hidden, secondary indexes, defaults,
  foreign keys, users. The data of every table is copied.

  Run by Backup-SpigaDatabases.ps1 -CopyStats as the scheduled task account
  (SYSTEM), which then owns <Target>. Run it through the task
  (Start-ScheduledTask), not by hand, or the task account may no longer be
  able to replace a copy owned by someone else.
#>
[CmdletBinding()]
param(
    [string]$SqlInstance = '.\SQLEXPRESS',
    [string]$TargetDatabase = 'stats_copy',
    # Where the source connection string is read. -SourceConnectionString wins.
    [string]$SettingsFile = 'C:\inetpub\SpigaWeb\appsettings.Production.json',
    [string]$SourceConnectionString = '',
    [string]$LogFile = '',
    [int]$TimeoutSeconds = 3600
)

Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

function Write-Log([string]$Message, [string]$Level = 'INFO') {
    $line = '{0} [{1}] {2}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Level, $Message
    if ($LogFile) { Add-Content -Path $LogFile -Value $line -Encoding UTF8 }
    Write-Host $line
}
function Quote-Name([string]$Name) { '[' + $Name.Replace(']', ']]') + ']' }
function Quote-String([string]$Text) { "N'" + $Text.Replace("'", "''") + "'" }

function Open-Connection([string]$ConnectionString) {
    $cn = New-Object System.Data.SqlClient.SqlConnection $ConnectionString
    $cn.Open()
    return $cn
}
function Invoke-Query($Connection, [string]$Sql) {
    $cmd = $Connection.CreateCommand(); $cmd.CommandText = $Sql; $cmd.CommandTimeout = $TimeoutSeconds
    $table = New-Object System.Data.DataTable
    $reader = $cmd.ExecuteReader()
    try { $table.Load($reader) } finally { $reader.Dispose() }
    return , $table
}
function Invoke-NonQuery($Connection, [string]$Sql) {
    $cmd = $Connection.CreateCommand(); $cmd.CommandText = $Sql; $cmd.CommandTimeout = $TimeoutSeconds
    $cmd.ExecuteNonQuery() | Out-Null
}
function Get-Count($Connection, [string]$Table) {
    $cmd = $Connection.CreateCommand(); $cmd.CommandText = "SELECT COUNT_BIG(*) FROM $Table"; $cmd.CommandTimeout = $TimeoutSeconds
    [long]$cmd.ExecuteScalar()
}

# SQL type of a column, as written in CREATE TABLE.
function Get-ColumnType($Col) {
    $t = [string]$Col.type_name
    $len = [int]$Col.max_length
    switch -Regex ($t) {
        '^(varchar|char|varbinary|binary)$' { if ($len -eq -1) { return "$t(max)" } else { return "$t($len)" } }
        '^(nvarchar|nchar)$' { if ($len -eq -1) { return "$t(max)" } else { return "$t($($len / 2))" } }
        '^(decimal|numeric)$' { return "$t($($Col.precision),$($Col.scale))" }
        '^(datetime2|time|datetimeoffset)$' { return "$t($($Col.scale))" }
        default { return $t }
    }
}

# --- Source ---------------------------------------------------------------
if (-not $SourceConnectionString) {
    if (-not (Test-Path -LiteralPath $SettingsFile)) { throw "Settings file not found: $SettingsFile" }
    $SourceConnectionString = (Get-Content -LiteralPath $SettingsFile -Raw | ConvertFrom-Json).Spiga.Production.SqlServer
    if (-not $SourceConnectionString) { throw "No Spiga.Production.SqlServer in $SettingsFile" }
}
$builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder $SourceConnectionString
$builder['Application Name'] = 'SpigaBackupCopy'
$builder['Connect Timeout'] = 30
$sourceName = "$($builder.DataSource)/$($builder.InitialCatalog)"

$stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
$newDb = "${TargetDatabase}_new"
$qNew = Quote-Name $newDb
$qTarget = Quote-Name $TargetDatabase
$localCs = "Server=$SqlInstance;Database=master;Integrated Security=True;Application Name=SpigaBackupCopy"

Write-Log "[copy] $sourceName -> $SqlInstance/$TargetDatabase"
$started = Get-Date
$src = $null; $local = $null
try {
    $src = Open-Connection $builder.ConnectionString
    $local = Open-Connection $localCs

    $tables = Invoke-Query $src @"
SELECT t.object_id, s.name AS schema_name, t.name AS table_name
FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
WHERE t.is_ms_shipped = 0 ORDER BY s.name, t.name
"@
    $columns = Invoke-Query $src @"
SELECT c.object_id, c.column_id, c.name, TYPE_NAME(c.system_type_id) AS type_name, c.max_length, c.precision, c.scale,
       c.is_nullable, c.is_computed, c.collation_name,
       CAST(ic.seed_value AS bigint) AS seed, CAST(ic.increment_value AS bigint) AS incr, ic.object_id AS ident
FROM sys.columns c
JOIN sys.tables t ON t.object_id = c.object_id
LEFT JOIN sys.identity_columns ic ON ic.object_id = c.object_id AND ic.column_id = c.column_id
ORDER BY c.object_id, c.column_id
"@
    $pkCols = Invoke-Query $src @"
SELECT i.object_id, i.name AS pk_name, c.name AS column_name, ic.is_descending_key, i.type_desc
FROM sys.indexes i
JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
WHERE i.is_primary_key = 1 ORDER BY i.object_id, ic.key_ordinal
"@
    $hidden = Invoke-Query $src "SELECT type_desc, name FROM sys.objects WHERE is_ms_shipped = 0 AND type IN ('V','P','FN','IF','TF','TR')"
    if ($tables.Rows.Count -eq 0) { throw "No table visible in $sourceName" }

    # --- New local database, files named with the run's timestamp ----------
    $paths = (Invoke-Query $local "SELECT CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(260)) AS d, CAST(SERVERPROPERTY('InstanceDefaultLogPath') AS nvarchar(260)) AS l").Rows[0]
    if ((Invoke-Query $local "SELECT DB_ID($(Quote-String $newDb)) AS id").Rows[0].id -isnot [DBNull]) {
        Write-Log "[copy] dropping leftover $newDb from an interrupted run" 'WARN'
        Invoke-NonQuery $local "ALTER DATABASE $qNew SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE $qNew"
    }
    $dataFile = Join-Path $paths.d "${TargetDatabase}_$stamp.mdf"
    $logFileDb = Join-Path $paths.l "${TargetDatabase}_${stamp}_log.ldf"
    Invoke-NonQuery $local ("CREATE DATABASE $qNew ON (NAME = {0}, FILENAME = {1}) LOG ON (NAME = {2}, FILENAME = {3})" -f `
        (Quote-Name "${TargetDatabase}_$stamp"), (Quote-String $dataFile), (Quote-Name "${TargetDatabase}_${stamp}_log"), (Quote-String $logFileDb))
    Invoke-NonQuery $local "ALTER DATABASE $qNew SET RECOVERY SIMPLE"

    $total = 0L
    foreach ($t in $tables.Rows) {
        $schema = [string]$t.schema_name; $name = [string]$t.table_name
        $qTable = "$(Quote-Name $schema).$(Quote-Name $name)"
        $cols = @($columns.Rows | Where-Object { $_.object_id -eq $t.object_id })
        # Computed and rowversion columns cannot be inserted: their values are not data.
        $copyCols = @($cols | Where-Object { -not $_.is_computed -and $_.type_name -ne 'timestamp' })
        $defs = foreach ($c in $copyCols) {
            $d = "$(Quote-Name $c.name) $(Get-ColumnType $c)"
            if ($c.collation_name -isnot [DBNull]) { $d += " COLLATE $($c.collation_name)" }
            if ($c.ident -isnot [DBNull]) { $d += " IDENTITY($($c.seed),$($c.incr))" }
            $d + $(if ($c.is_nullable) { ' NULL' } else { ' NOT NULL' })
        }
        $pk = @($pkCols.Rows | Where-Object { $_.object_id -eq $t.object_id })
        if ($pk.Count -gt 0) {
            $kind = if ($pk[0].type_desc -eq 'CLUSTERED') { 'CLUSTERED' } else { 'NONCLUSTERED' }
            $keys = ($pk | ForEach-Object { "$(Quote-Name $_.column_name)$(if ($_.is_descending_key) { ' DESC' })" }) -join ', '
            $defs += "CONSTRAINT $(Quote-Name $pk[0].pk_name) PRIMARY KEY $kind ($keys)"
        }
        $schemaSql = if ($schema -ne 'dbo') { "IF SCHEMA_ID($(Quote-String $schema)) IS NULL EXEC (N'CREATE SCHEMA $(Quote-Name $schema)');`n" } else { '' }
        Invoke-NonQuery $local "USE $qNew;`n$schemaSql CREATE TABLE $qTable (`n  $($defs -join ",`n  ")`n)"

        $before = Get-Count $src $qTable
        $colList = ($copyCols | ForEach-Object { Quote-Name $_.name }) -join ', '
        $cmd = $src.CreateCommand(); $cmd.CommandText = "SELECT $colList FROM $qTable"; $cmd.CommandTimeout = $TimeoutSeconds
        $reader = $cmd.ExecuteReader()
        try {
            $bulk = New-Object System.Data.SqlClient.SqlBulkCopy ("Server=$SqlInstance;Database=$newDb;Integrated Security=True;Application Name=SpigaBackupCopy"), ([System.Data.SqlClient.SqlBulkCopyOptions]::KeepIdentity -bor [System.Data.SqlClient.SqlBulkCopyOptions]::KeepNulls -bor [System.Data.SqlClient.SqlBulkCopyOptions]::TableLock)
            try {
                $bulk.DestinationTableName = $qTable
                $bulk.BatchSize = 10000
                $bulk.BulkCopyTimeout = $TimeoutSeconds
                foreach ($c in $copyCols) { $bulk.ColumnMappings.Add([string]$c.name, [string]$c.name) | Out-Null }
                $bulk.WriteToServer($reader)
            } finally { $bulk.Close() }
        } finally { $reader.Dispose() }
        $after = Get-Count $src $qTable
        Invoke-NonQuery $local "USE $qNew"
        $copied = Get-Count $local "$qNew.$qTable"
        $low = [math]::Min($before, $after); $high = [math]::Max($before, $after)
        if ($copied -lt $low -or $copied -gt $high) {
            throw "$schema.$name : $copied rows copied, source had $before before and $after after"
        }
        $total += $copied
        Write-Log "[copy]   $schema.$name : $copied rows"
    }

    foreach ($h in $hidden.Rows) { Write-Log "[copy]   not copied ($($h.type_desc), only table data is copied): $($h.name)" 'WARN' }

    # --- Swap: only now is the previous copy replaced -----------------------
    Invoke-NonQuery $local 'USE master'
    if ((Invoke-Query $local "SELECT DB_ID($(Quote-String $TargetDatabase)) AS id").Rows[0].id -isnot [DBNull]) {
        Invoke-NonQuery $local "ALTER DATABASE $qTarget SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE $qTarget"
    }
    # The bulk copy's pooled connections still sit in the new database.
    [System.Data.SqlClient.SqlConnection]::ClearAllPools()
    Invoke-NonQuery $local "ALTER DATABASE $qNew SET SINGLE_USER WITH ROLLBACK IMMEDIATE"
    Invoke-NonQuery $local "ALTER DATABASE $qNew MODIFY NAME = $qTarget"
    Invoke-NonQuery $local "ALTER DATABASE $qTarget SET MULTI_USER"
    Write-Log ("[copy] OK, {0} tables, {1} rows in {2:n0} s" -f $tables.Rows.Count, $total, ((Get-Date) - $started).TotalSeconds)
    exit 0
} catch {
    Write-Log "[copy] FAILED: $($_.Exception.Message)" 'ERROR'
    Write-Log "[copy] the previous $TargetDatabase is kept" 'ERROR'
    if ($local) {
        try {
            Invoke-NonQuery $local 'USE master'
            if ((Invoke-Query $local "SELECT DB_ID($(Quote-String $newDb)) AS id").Rows[0].id -isnot [DBNull]) {
                Invoke-NonQuery $local "ALTER DATABASE $qNew SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE $qNew"
            }
        } catch { Write-Log "[copy] could not drop $newDb : $($_.Exception.Message)" 'WARN' }
    }
    exit 1
} finally {
    if ($src) { $src.Dispose() }
    if ($local) { $local.Dispose() }
}
