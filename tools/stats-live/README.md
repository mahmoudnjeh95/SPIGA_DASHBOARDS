# Live copy of `stats` on the web server

The site can read the production figures from a local copy, `stats_live`, kept
about 30 seconds behind the Stiavelli PC. StatsViewer and the collectors keep
writing to `stats` as before. **Nothing changes on the Stiavelli PC**: the copy
uses the site's read-only login.

It is not a backup, and not `stats_copy` (a full copy made every 6 hours by
`tools/db-backup`, which stays).

Both switches are off by default, in the section `Spiga:StatsLive`:

| Setting | Default | Effect |
|---|---|---|
| `SqlServer` | empty | connection string of `stats_live`. Set: the site keeps the copy up to date |
| `Read` | `false` | `true`: the screens read the copy |
| `EverySeconds` | 30 | time between two passes (at least 10) |

## Install

1. Elevated PowerShell on the web server:
   ```powershell
   .\Install-StatsLive.ps1
   ```
2. **Start the copy**: in `C:\inetpub\SpigaWeb\appsettings.Production.json`
   (server only, never in git), inside `"Spiga"`:
   ```json
   "StatsLive": {
     "SqlServer": "Server=.\\SQLEXPRESS;Database=stats_live;Integrated Security=true;TrustServerCertificate=true;Command Timeout=60",
     "Read": false
   }
   ```
   then recycle the application pool `SpigaWeb`. The first copy reads both
   tables once from end to end.
3. **Watch it for a few days** (below). The screens still read the Stiavelli PC.
4. **Use it**: set `Read` to `true` and recycle the application pool.

To go back: `Read` to `false`, recycle. To stop the copy: empty `SqlServer`.

## Checking it

```sql
SELECT * FROM stats_live.dbo.CopyInfo;                          -- Ready = 1, CopiedAt under a minute old
SELECT TOP 50 * FROM stats_live.dbo.CopyChecks ORDER BY Id DESC; -- Differences
```

Recent days are compared with `stats` every 10 minutes, the whole history once
a night. A day that differs is copied again. A few differences on the current
day are normal (rows written late). Differences on old days, night after
night, are not: do not set `Read`.

## When the site reads the copy

| Situation | The screens read |
|---|---|
| Copy up to date | the copy |
| Copy more than 2 minutes behind, or the clocks of the two servers more than 30 s apart | the Stiavelli PC |
| Stiavelli PC does not answer | the copy, with the time of the last data |

A day that `stats` no longer has at all is kept in the copy when it is more
than 7 days old, so the copy keeps the history if Stiavelli purges its own.
