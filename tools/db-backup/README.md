# Automatic database backup

Backs up `spiga_suivi` (application) and `stats` (Stiavelli) on the site's
SQL Server **every 6 hours**. A new backup is checked before anything old is
deleted. SQL Server Express has no SQL Agent, so a Windows scheduled task
runs it.

## How one run works

For each database:

1. `BACKUP DATABASE … WITH CHECKSUM` to a new file `C:\SpigaBackups\<db>_yyyyMMdd_HHmmss.bak`.
2. `RESTORE VERIFYONLY … WITH CHECKSUM`: SQL Server reads the whole file back and checks every page.
3. The file's SHA-256 is written next to it (`.bak.sha256`).
4. If `-CopyTo` is set, the file is copied there, and the copy's SHA-256 must match.
5. **Only if all of this succeeded** are older backups deleted.

If any step fails, the new file is removed and **the older backups stay**.
The run then exits with code 1 and writes an error to the Windows
*Application* log (source `SpigaBackup`, event 1001) and to
`last_status.json`.

### What is kept

| Setting | Default | Keeps |
|---|---|---|
| `-Keep` | 4 | the newest 4 backups (the last 24 h) |
| `-KeepDaily` | 7 | plus the newest backup of each of the last 7 days |

So by default about 10 files are kept per database. `-Keep 1 -KeepDaily 0`
keeps only the latest backup. That is not recommended: data deleted by
mistake and noticed the next day, or a problem that a checksum cannot see,
could no longer be recovered.

## Install (once, on the server)

In an elevated PowerShell, with a Windows account that is sysadmin on SQL
Server:

```powershell
cd <repo>\tools\db-backup
.\Install-SpigaBackup.ps1 -RunNow
# with a copy on the NAS:
.\Install-SpigaBackup.ps1 -CopyTo \\NAS\spiga-backups -RunNow
```

This creates the scheduled task **« SPIGA - Sauvegarde des bases »**, which
runs at 00:00, 06:00, 12:00 and 18:00 as SYSTEM. It gives SYSTEM
`db_backupoperator` and `CREATE ANY DATABASE` (needed by `RESTORE
VERIFYONLY`). The backup folder is limited to Administrators, SYSTEM and the
SQL Server service, because a backup contains the application's accounts.

Run the install again to change a setting.

### The Stiavelli database (`stats`)

`stats` is not on the web server: it is on the Stiavelli PC
(`10.16.37.250\SQLEXPRESS`), where the SPIGA login (`spiga_dash`) can only
read. It cannot run `BACKUP DATABASE` there, and that PC accepts neither file
sharing nor remote PowerShell from the web server. So on the web server:

```powershell
.\Install-SpigaBackup.ps1 -Databases spiga_suivi -CopyStats -RunNow
```

Before each backup, `Copy-StatsDatabase.ps1` copies every table of `stats`
(same columns, identity values and primary keys) into a local database
**`stats_copy`**, using the connection string of
`C:\inetpub\SpigaWeb\appsettings.Production.json`. Each table's row count is
checked against the source. Only when every table succeeded is the previous
`stats_copy` replaced. `stats_copy` is then backed up, verified and kept like
the other databases. If the copy fails, the older backups of `stats_copy`
stay and the run is reported as failed. The full copy takes about 20 s.

This protects the **data**. It is not an image of the Stiavelli database:
views, procedures, secondary indexes, defaults and users are not copied (the
read-only login cannot read the view `ProductionLots`). To bring data back,
restore a `stats_copy_*.bak` under another name and copy the rows needed into
`stats`, with an account that can write there. A real backup of `stats` needs
this tool installed on the Stiavelli PC itself, by its administrator.

**Network share in a workgroup (no domain):** SYSTEM cannot log on to the
share. Create a local account with the same name and password on the server
and on the NAS, then pass it with `-RunAs .\spigabackup`. The installer asks
for its password once.

Options: `-SqlInstance` (`.\SQLEXPRESS`), `-Databases`, `-BackupFolder`
(`C:\SpigaBackups`), `-EveryHours` (6), `-StartAt` (`00:00`), `-Keep`,
`-KeepDaily`, `-CopyTo`, `-RunAs`.

## Checking it works

- `C:\SpigaBackups\last_status.json`: result of the last run.
- `last_success.json`: the last run where everything succeeded.
- `C:\SpigaBackups\logs\backup_yyyyMM.log`: details of every run.
- Event Viewer › Windows Logs › Application › source `SpigaBackup`.

## Restore

`Restore-SpigaDatabase.ps1` (also copied to `C:\ProgramData\SpigaBackup`)
checks the SHA-256 and the CHECKSUM before restoring.

**Test a backup** (do it once after installing, then from time to time).
This restores under another name, checks it, and drops it:

```powershell
.\Restore-SpigaDatabase.ps1 -BackupFile C:\SpigaBackups\spiga_suivi_20261206_060000.bak `
    -Database spiga_suivi_restoretest -Check -DropAfter
```

**Replace the live database.** First close the application on the PCs. The
restore disconnects everyone:

```powershell
.\Restore-SpigaDatabase.ps1 -BackupFile C:\SpigaBackups\spiga_suivi_20261206_060000.bak `
    -Database spiga_suivi -Replace
```

The PCs' logins keep working after a restore on the same server.

## Limits

- **Loss:** at most the last 6 hours. If that is too much, lower
  `-EveryHours`. Going below about 1 h needs log backups (FULL recovery
  model), which this tool does not do.
- **Same machine:** backups kept only on the server's disk are lost with
  it, for example to a disk failure, theft or ransomware. Set `-CopyTo` to
  a NAS or share, and keep an offline copy now and then (for example a USB
  drive once a week).

## Alert on the web dashboard

Signed-in **administrators** see a « Sauvegardes (n) » button in the top bar
of the web dashboard when a backup is late (older than 7 h) or missing:

- `spiga_suivi` and `stats_copy`: last full backup in the web server's SQL
  Server history (`msdb`);
- `stats`: last full backup in the Stiavelli PC's history, read through the
  site's `spiga_dash` login;
- the copies of `stats` received in `C:\SpigaStatsBackups\stats`.

Settings: `Spiga:BackupMonitor` in `src/Spiga.Web/appsettings.json`. It is
read at most every 5 minutes. The site's account must be able to list the
copies folder (names and dates only, not the files' contents). It needs list
(RD), read-attributes (RA) and synchronize (S): without RA the folder looks
missing (« introuvable ou non accessible »), without S listing it is denied
(« non lisible »):

```powershell
icacls C:\SpigaStatsBackups\stats /grant "IIS APPPOOL\SpigaWeb:(RD,RA,S)"
```
