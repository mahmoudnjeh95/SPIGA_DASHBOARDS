<#
.SYNOPSIS
  Installs the automatic SPIGA database backup on the SQL Server PC: a
  scheduled task that runs Backup-SpigaDatabases.ps1 every 6 hours.

.DESCRIPTION
  Run once, on the server, in an elevated PowerShell, with a Windows account
  that is sysadmin on the SQL Server (the one that installed SQL Express
  usually is). It:

    1. copies Backup-SpigaDatabases.ps1 to C:\ProgramData\SpigaBackup;
    2. creates the backup folder, readable only by Administrators, SYSTEM,
       the SQL Server service and the task account (a backup holds the
       accounts and password hashes of the application);
    3. gives the task account, on the SQL Server, db_backupoperator in each
       database and CREATE ANY DATABASE (needed by RESTORE VERIFYONLY);
    4. registers the Windows event source SpigaBackup;
    5. registers the scheduled task « SPIGA - Sauvegarde des bases ».

  Running it again updates everything (new parameters, new script version).

  The task runs as SYSTEM by default. To copy to a network share in a
  workgroup (no domain), SYSTEM cannot authenticate on the share: give
  -RunAs a local account that has the same user name and password on the
  NAS, or a domain account; the password is asked once.

.EXAMPLE
  .\Install-SpigaBackup.ps1
.EXAMPLE
  .\Install-SpigaBackup.ps1 -CopyTo \\NAS\spiga-backups -RunAs .\spigabackup -RunNow
.EXAMPLE
  # On the web server: spiga_suivi, plus a copy of stats from the Stiavelli PC
  .\Install-SpigaBackup.ps1 -Databases spiga_suivi -CopyStats -RunNow
#>
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [string]$SqlInstance = '.\SQLEXPRESS',
    [string[]]$Databases = @('spiga_suivi', 'stats'),
    [string]$BackupFolder = 'C:\SpigaBackups',
    [ValidateRange(1, 1000)][int]$Keep = 4,
    [ValidateRange(0, 3650)][int]$KeepDaily = 7,
    [string]$CopyTo = '',
    [ValidateRange(1, 24)][int]$EveryHours = 6,
    # First run of the day; then every -EveryHours (00:00, 06:00, 12:00, 18:00).
    [string]$StartAt = '00:00',
    [string]$RunAs = 'NT AUTHORITY\SYSTEM',
    [string]$InstallFolder = (Join-Path $env:ProgramData 'SpigaBackup'),
    # Also copy the Stiavelli database (stats, on another PC where the SPIGA
    # login can only read) into a local database and back up that copy.
    # See Copy-StatsDatabase.ps1.
    [switch]$CopyStats,
    [string]$StatsCopyDatabase = 'stats_copy',
    [switch]$RunNow
)

Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'
$taskName = 'SPIGA - Sauvegarde des bases'
$Databases = @($Databases | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })

function Write-Step([string]$Text) { Write-Host "==> $Text" -ForegroundColor Cyan }

function Invoke-Sql([string]$Sql, [switch]$Scalar) {
    $cn = New-Object System.Data.SqlClient.SqlConnection "Server=$SqlInstance;Database=master;Integrated Security=True;Application Name=SpigaBackupInstall"
    $cn.Open()
    try {
        $cmd = $cn.CreateCommand(); $cmd.CommandText = $Sql; $cmd.CommandTimeout = 120
        if ($Scalar) { return $cmd.ExecuteScalar() }
        $cmd.ExecuteNonQuery() | Out-Null
    } finally { $cn.Dispose() }
}
function Quote-Name([string]$Name) { '[' + $Name.Replace(']', ']]') + ']' }
function Quote-String([string]$Text) { "N'" + $Text.Replace("'", "''") + "'" }

# A scheduled task with a stored password logs on as a batch job; a plain
# local account does not have that right by default (logon fails with
# 0xC000015B and the task never starts). Adds only that right, to that account.
function Grant-BatchLogonRight([string]$Account) {
    if (-not ('SpigaLsa' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Security.Principal;
public static class SpigaLsa {
    [StructLayout(LayoutKind.Sequential)] struct LSA_UNICODE_STRING { public ushort Length; public ushort MaximumLength; public IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)] struct LSA_OBJECT_ATTRIBUTES { public int Length; public IntPtr RootDirectory; public IntPtr ObjectName; public uint Attributes; public IntPtr SecurityDescriptor; public IntPtr SecurityQualityOfService; }
    [DllImport("advapi32.dll")] static extern uint LsaOpenPolicy(IntPtr SystemName, ref LSA_OBJECT_ATTRIBUTES ObjectAttributes, uint DesiredAccess, out IntPtr PolicyHandle);
    [DllImport("advapi32.dll")] static extern uint LsaAddAccountRights(IntPtr PolicyHandle, byte[] AccountSid, LSA_UNICODE_STRING[] UserRights, uint CountOfRights);
    [DllImport("advapi32.dll")] static extern uint LsaClose(IntPtr PolicyHandle);
    [DllImport("advapi32.dll")] static extern int LsaNtStatusToWinError(uint Status);
    public static void Grant(string account, string right) {
        var sid = (SecurityIdentifier)new NTAccount(account).Translate(typeof(SecurityIdentifier));
        var bytes = new byte[sid.BinaryLength]; sid.GetBinaryForm(bytes, 0);
        var attrs = new LSA_OBJECT_ATTRIBUTES();
        IntPtr policy;
        uint st = LsaOpenPolicy(IntPtr.Zero, ref attrs, 0x00000800 | 0x00000010, out policy); // POLICY_LOOKUP_NAMES | POLICY_CREATE_ACCOUNT
        if (st != 0) throw new System.ComponentModel.Win32Exception(LsaNtStatusToWinError(st));
        IntPtr buf = Marshal.StringToHGlobalUni(right);
        try {
            var s = new LSA_UNICODE_STRING { Buffer = buf, Length = (ushort)(right.Length * 2), MaximumLength = (ushort)((right.Length + 1) * 2) };
            st = LsaAddAccountRights(policy, bytes, new[] { s }, 1);
            if (st != 0) throw new System.ComponentModel.Win32Exception(LsaNtStatusToWinError(st));
        } finally { Marshal.FreeHGlobal(buf); LsaClose(policy); }
    }
}
'@
    }
    [SpigaLsa]::Grant($Account, 'SeBatchLogonRight')
}

# '.\SQLEXPRESS' -> MSSQL$SQLEXPRESS ; '.', 'localhost', 'PC01' -> MSSQLSERVER
$instanceName = if ($SqlInstance -match '\\(.+)$') { $Matches[1] } else { 'MSSQLSERVER' }
$sqlService = if ($instanceName -eq 'MSSQLSERVER') { 'MSSQLSERVER' } else { "MSSQL`$$instanceName" }

$isSystem = $RunAs -in @('NT AUTHORITY\SYSTEM', 'SYSTEM')
if ($isSystem) { $RunAs = 'NT AUTHORITY\SYSTEM' }
elseif ($RunAs.StartsWith('.\')) { $RunAs = "$env:COMPUTERNAME\$($RunAs.Substring(2))" }
# SQL login name: SYSTEM is localized (AUTORITE NT\Système on French Windows).
$sqlLogin = if ($isSystem) { (New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-18').Translate([System.Security.Principal.NTAccount]).Value } else { $RunAs }

# 1. Script
Write-Step "Script -> $InstallFolder"
New-Item -ItemType Directory -Force -Path $InstallFolder | Out-Null
$script = Join-Path $InstallFolder 'Backup-SpigaDatabases.ps1'
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Backup-SpigaDatabases.ps1') -Destination $script -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Restore-SpigaDatabase.ps1') -Destination $InstallFolder -Force
if ($CopyStats) { Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Copy-StatsDatabase.ps1') -Destination $InstallFolder -Force }
if ($CopyStats -and $StatsCopyDatabase -notin $Databases) { $Databases += $StatsCopyDatabase }

# 2. Backup folder, private
Write-Step "Backup folder $BackupFolder (service $sqlService)"
New-Item -ItemType Directory -Force -Path $BackupFolder | Out-Null
& icacls $BackupFolder /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' "NT SERVICE\${sqlService}:(OI)(CI)M" | Out-Null
if ($LASTEXITCODE -ne 0) { throw "icacls failed on $BackupFolder (is the SQL Server service $sqlService on this PC?)" }
if (-not $isSystem) {
    & icacls $BackupFolder /grant:r "${RunAs}:(OI)(CI)M" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls: cannot grant $RunAs on $BackupFolder" }
}

# 3. SQL Server rights of the task account
Write-Step "SQL Server rights for $sqlLogin on $SqlInstance"
$login = Quote-String $sqlLogin
Invoke-Sql @"
-- Looked up by SID: the login may be stored under another spelling.
DECLARE @name sysname = (SELECT name FROM sys.server_principals WHERE sid = SUSER_SID($login));
IF @name IS NULL
BEGIN
    CREATE LOGIN $(Quote-Name $sqlLogin) FROM WINDOWS;
    SET @name = $login;
END
DECLARE @grant nvarchar(max) = N'GRANT CREATE ANY DATABASE TO ' + QUOTENAME(@name);
EXEC (@grant);
"@ | Out-Null
foreach ($db in $Databases) {
    # The copy of stats is created, and so owned, by the task account itself.
    if ($CopyStats -and $db -eq $StatsCopyDatabase) { continue }
    if ((Invoke-Sql -Scalar "SELECT DB_ID($(Quote-String $db))") -is [DBNull]) { throw "Database $db does not exist on $SqlInstance" }
    # The login may already be mapped to a user of another name in this database.
    Invoke-Sql @"
USE $(Quote-Name $db);
DECLARE @user sysname = (SELECT dp.name FROM sys.database_principals dp WHERE dp.sid = SUSER_SID($login));
IF @user IS NULL
BEGIN
    DECLARE @name sysname = (SELECT name FROM sys.server_principals WHERE sid = SUSER_SID($login));
    DECLARE @create nvarchar(max) = N'CREATE USER ' + QUOTENAME(@name) + N' FOR LOGIN ' + QUOTENAME(@name);
    EXEC (@create);
    SET @user = @name;
END
DECLARE @addRole nvarchar(max) = N'ALTER ROLE db_backupoperator ADD MEMBER ' + QUOTENAME(@user);
IF @user <> N'dbo' AND IS_ROLEMEMBER(N'db_backupoperator', @user) = 0
    EXEC (@addRole);
"@ | Out-Null
    Write-Host "    $db : db_backupoperator"
}

# 4. Event source
if (-not [System.Diagnostics.EventLog]::SourceExists('SpigaBackup')) {
    Write-Step 'Event source SpigaBackup (Application log)'
    New-EventLog -LogName Application -Source SpigaBackup
}

# 5. Scheduled task
Write-Step "Scheduled task « $taskName » every $EveryHours h from $StartAt"
$arguments = @(
    '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$script`"",
    '-SqlInstance', "`"$SqlInstance`"",
    '-Databases', "`"$($Databases -join ',')`"",
    '-BackupFolder', "`"$BackupFolder`"",
    '-Keep', $Keep, '-KeepDaily', $KeepDaily
)
if ($CopyTo) { $arguments += @('-CopyTo', "`"$CopyTo`"") }
if ($CopyStats) { $arguments += @('-CopyStats', '-StatsCopyDatabase', "`"$StatsCopyDatabase`"") }
$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument ($arguments -join ' ') -WorkingDirectory $InstallFolder
$trigger = New-ScheduledTaskTrigger -Once -At ([datetime]::Today.Add([timespan]::Parse($StartAt))) -RepetitionInterval (New-TimeSpan -Hours $EveryHours)
$settings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -StartWhenAvailable `
    -ExecutionTimeLimit (New-TimeSpan -Hours ([math]::Max(1, $EveryHours - 1))) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
$description = "Sauvegarde SPIGA ($($Databases -join ', ')) toutes les $EveryHours h dans $BackupFolder, vérifiée (CHECKSUM) avant de supprimer les anciennes. Journal : $BackupFolder\logs"

if ($isSystem) {
    $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Settings $settings -Principal $principal -Description $description -Force | Out-Null
} else {
    Write-Host "    $RunAs : Log on as a batch job"
    Grant-BatchLogonRight $RunAs
    $cred = Get-Credential -UserName $RunAs -Message "Password of $RunAs (runs the backup task)"
    Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Settings $settings -Description $description `
        -User $RunAs -Password $cred.GetNetworkCredential().Password -RunLevel Highest -Force | Out-Null
}

Write-Host ''
Write-Host "Installed. Backups: $BackupFolder ; log: $BackupFolder\logs ; status: $BackupFolder\last_status.json" -ForegroundColor Green
if ($RunNow) {
    Write-Step 'First backup now'
    Start-ScheduledTask -TaskName $taskName
    Write-Host "Running in the background; follow $BackupFolder\logs\backup_$(Get-Date -Format 'yyyyMM').log"
}
