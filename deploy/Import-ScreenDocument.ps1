<#
.SYNOPSIS
  ONE-TIME: puts a file in place as the document of the screens (the
  « Document externe » slide of SPIGA Dashboard / SPIGA TV), as if imported
  with « Document ». Run once by the deploy job, then removed with it.

  Writes the same record as ScreenDocumentService (AppSettings, key
  tableau-de-bord.document: Name, Content base64, ImportedAt, ImportedBy).
  The site reads it again within a minute: no restart.
#>
[CmdletBinding()]
param([Parameter(Mandatory)] [string] $Path)

$ErrorActionPreference = 'Stop'
if (-not $env:SPIGA_ADMIN_SQL) { throw 'SPIGA_ADMIN_SQL is empty' }

$file = (Resolve-Path $Path).Path
$bytes = [IO.File]::ReadAllBytes($file)
$name = [IO.Path]::GetFileName($file)
Write-Host "==> Screen document: $name ($($bytes.Length) bytes)"

$json = [ordered]@{
    Name       = $name
    Content    = [Convert]::ToBase64String($bytes)
    ImportedAt = (Get-Date).ToString('yyyy-MM-ddTHH:mm:ss')
    ImportedBy = 'deploiement'
} | ConvertTo-Json -Compress

$connection = New-Object System.Data.SqlClient.SqlConnection $env:SPIGA_ADMIN_SQL
$connection.Open()
try {
    $command = $connection.CreateCommand()
    $command.CommandText = @'
UPDATE AppSettings SET Value = @json, UpdatedAt = SYSDATETIME(), UpdatedBy = 'deploiement' WHERE [Key] = 'tableau-de-bord.document';
IF @@ROWCOUNT = 0
    INSERT INTO AppSettings ([Key], Value, UpdatedAt, UpdatedBy) VALUES ('tableau-de-bord.document', @json, SYSDATETIME(), 'deploiement');
'@
    $parameter = $command.Parameters.Add('@json', [Data.SqlDbType]::NVarChar, -1)
    $parameter.Value = $json
    [void] $command.ExecuteNonQuery()
} finally {
    $connection.Close()
}
Write-Host '==> Imported: on every screen within a minute.'
