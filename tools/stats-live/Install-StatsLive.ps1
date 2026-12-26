<#
.SYNOPSIS
  Creates the empty database of the live copy of stats (stats_live) on this
  server, and lets the web site write in it. Changes nothing on the Stiavelli
  PC, in spiga_suivi or in the site's settings. Safe to run again.

.DESCRIPTION
  Elevated PowerShell, with a Windows account that is sysadmin on SQL Server.
  The site fills the database once Spiga:StatsLive:SqlServer is set (README.md).
#>
[CmdletBinding()]
param(
    [string]$SqlInstance = '.\SQLEXPRESS',
    [ValidatePattern('^\w+$')][string]$Database = 'stats_live',
    [string]$SiteLogin = 'IIS APPPOOL\SpigaWeb'
)
Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

$login = $SiteLogin.Replace(']', ']]')
$loginText = $SiteLogin.Replace("'", "''")
$cn = New-Object System.Data.SqlClient.SqlConnection "Server=$SqlInstance;Database=master;Integrated Security=True;TrustServerCertificate=True;Application Name=InstallStatsLive"
$cn.Open()
try {
    function Invoke-Sql([string]$Sql) {
        $cmd = $cn.CreateCommand(); $cmd.CommandText = $Sql; $cmd.CommandTimeout = 600
        $cmd.ExecuteNonQuery() | Out-Null
    }
    Invoke-Sql "IF DB_ID('$Database') IS NULL CREATE DATABASE [$Database] COLLATE French_CI_AS"
    # Simple recovery: everything in it can be copied again. Row versioning:
    # the screens never wait for the copy, nor the copy for the screens.
    Invoke-Sql "ALTER DATABASE [$Database] SET RECOVERY SIMPLE; ALTER DATABASE [$Database] SET AUTO_CLOSE OFF"
    Invoke-Sql "IF (SELECT is_read_committed_snapshot_on FROM sys.databases WHERE name = '$Database') = 0 ALTER DATABASE [$Database] SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK AFTER 5 SECONDS"
    $cn.ChangeDatabase($Database)
    Invoke-Sql (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'stats_live.sql') -Raw -Encoding UTF8)
    Invoke-Sql @"
IF SUSER_ID('$loginText') IS NULL THROW 50000, 'Unknown SQL Server login: $loginText', 1;
IF USER_ID('$loginText') IS NULL CREATE USER [$login] FOR LOGIN [$login];
ALTER ROLE db_datareader ADD MEMBER [$login];
ALTER ROLE db_datawriter ADD MEMBER [$login];
"@
    Write-Host "OK: $Database is ready on $SqlInstance, empty. Next step: README.md, 'Start the copy'."
} finally { $cn.Dispose() }
