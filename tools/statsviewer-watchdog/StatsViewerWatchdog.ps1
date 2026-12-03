# SPIGA - keeps Stiavelli StatsViewer recording.
#  1. Starts it when it is not running (it crashes now and then, 0xc0000409 in
#     ucrtbase.dll, and nothing records production until it is started again).
#  2. Restarts it when a line's bag counter jumps backwards. A checkweigher
#     sometimes reloads an old saved state (CC03 on 08/11/2026 23:10: 597 528 ->
#     413 665 bags, lot number 596 -> 414); StatsViewer then stores no lot for
#     that line until it is restarted (39 h without lots that time).
#  3. Restarts it when it has stored nothing for $StallMinutes although SQL Server
#     is running and it is connected to the lines. StatsViewer opens its SQL
#     connection once at startup and never reopens it: when that connection
#     dies (SQL stopped on 11/11 and 13/11/2026, network change on 01/11 and
#     16/11/2026) every write fails until it is restarted.
#  4. Restarts it when a line keeps producing but no new lot is stored. A
#     checkweigher panel that reboots resets its lot number to 0 (Lotti.txt) without
#     touching the bag counter, so check 2 sees nothing; StatsViewer then drops the
#     lower lot numbers (PL03: panel rebooted 29/11/2026 08:26, last lot 63 618,
#     no lot for 26 h while the line ran). Only lines that had a lot stored by the
#     running instance count, so a line whose lots don't come back after a
#     restart doesn't cause a restart every few minutes.
# Run every minute by the scheduled task "SPIGA - StatsViewer watchdog".
# To close StatsViewer on purpose, disable that task first or it comes back within 2 minutes.
# Never start StatsViewer elevated: this task runs Limited and can't close an
# elevated one (seen 17/11 and 30/11/2026).
param(
    [string]$Exe = 'C:\statsinst\StatsViewer.exe',
    [string]$ProcessName = 'StatsViewer',
    [string]$Log = (Join-Path $PSScriptRoot 'statsviewer-watchdog.log'),
    [string]$ConnectionString = 'Server=.\SQLEXPRESS;Database=stats;Integrated Security=True;Connect Timeout=5;Application Name=SPIGA watchdog',
    # A drop of more than this many bags between two snapshots of one production.
    [int]$MinDrop = 500,
    # No snapshot stored for this long while connected to the lines = stalled.
    [int]$StallMinutes = 5,
    # Lot stall: the line's last lot is older than this, and since it the line made
    # more than LotStallLots lots' worth of bags (lot size = its last lot's), and at
    # least LotStallMinBags (PL03 lots = 50 bags, PC02 = 1000).
    [int]$LotStallMinutes = 15,
    [int]$LotStallLots = 3,
    [int]$LotStallMinBags = 200,
    # Lines written by something other than StatsViewer (PC01: the SPIGA PC01
    # collector; RIC1/RIC2: the Ricciarelli collectors). Left out of every check.
    [string[]]$ExternalLines = @('PC01', 'RIC1', 'RIC2'),
    # Tests only: look for jumps as if it were this time, whatever the process start time.
    [Nullable[datetime]]$TestNow = $null,
    # Tests only: report what would be done, never close or start StatsViewer.
    [switch]$DryRun
)

function Write-Log($message) {
    $line = '{0:yyyy-MM-dd HH:mm:ss}  {1}' -f (Get-Date), $message
    if ($DryRun) { Write-Output "[dry run] $line"; return }
    Add-Content -Path $Log -Value $line
}

# SQL list of the lines StatsViewer does not write, e.g. 'PC01','RIC1'.
function Get-ExternalSql {
    $names = @($ExternalLines | ForEach-Object { "'" + $_.Replace("'", "''") + "'" })
    if ($names.Count -eq 0) { return "''" }
    return $names -join ','
}

function Start-Target {
    try {
        Start-Process -FilePath $Exe -WorkingDirectory (Split-Path $Exe)
    }
    catch {
        Write-Log "start failed: $_"
    }
}

# Close the running instances (gently, then by force) and start a new one.
# StatsViewer needs more than 15 s to close by itself (seen 17/11/2026).
function Restart-Target($running) {
    if ($DryRun) { Write-Log "would restart $ProcessName (dry run: left as it is)"; return }
    foreach ($p in $running) { [void]$p.CloseMainWindow() }
    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Process $ProcessName -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
    }
    $left = @(Get-Process $ProcessName -ErrorAction SilentlyContinue)
    if ($left.Count -gt 0) {
        Write-Log "$ProcessName did not close, stopping it"
        $left | Stop-Process -Force -Confirm:$false
        Start-Sleep -Seconds 2
    }
    if (Get-Process $ProcessName -ErrorAction SilentlyContinue) {
        Write-Log "$ProcessName could not be stopped, left as it is"
        return
    }
    Start-Target
}

function Open-Db {
    $connection = New-Object System.Data.SqlClient.SqlConnection $ConnectionString
    $connection.Open()
    return $connection
}

# Backward jumps of the last 15 minutes (read-only). Rows with 0 bags are
# StatsViewer glitches, not jumps.
function Get-CounterJumps([datetime]$now) {
    $connection = Open-Db
    try {
        $command = $connection.CreateCommand()
        $command.CommandTimeout = 20
        $command.CommandText = @'
WITH s AS (
    SELECT RTRIM(p.numero_linea) AS Line, p.tempo_fine AS AfterTime, p.totale_confezioni AS BagsAfter,
           LAG(p.totale_confezioni) OVER (PARTITION BY p.numero_linea, p.ID_produzione ORDER BY p.tempo_fine, p.progressivo) AS BagsBefore,
           LAG(p.tempo_fine)        OVER (PARTITION BY p.numero_linea, p.ID_produzione ORDER BY p.tempo_fine, p.progressivo) AS BeforeTime
    FROM produzione p
    WHERE p.numero_linea IN (SELECT MachineId FROM Machines WHERE MachineId NOT IN (__EXTERNAL__))
      AND p.tempo_fine >= @from AND p.tempo_fine <= @to
      AND p.totale_confezioni > 0
)
SELECT Line, BeforeTime, AfterTime, BagsBefore, BagsAfter
FROM s
WHERE BagsAfter < BagsBefore - @minDrop
ORDER BY AfterTime
'@.Replace('__EXTERNAL__', (Get-ExternalSql))
        [void]$command.Parameters.AddWithValue('@from', $now.AddMinutes(-15))
        [void]$command.Parameters.AddWithValue('@to', $now)
        [void]$command.Parameters.AddWithValue('@minDrop', $MinDrop)
        $table = New-Object System.Data.DataTable
        $reader = $command.ExecuteReader()
        $table.Load($reader)
        return @($table.Rows)
    }
    finally {
        $connection.Dispose()
    }
}

# Time of the newest snapshot StatsViewer stored (read-only; one index seek
# per line through IX_produzione_linea_fine).
function Get-LastStatsViewerWrite {
    $connection = Open-Db
    try {
        $command = $connection.CreateCommand()
        $command.CommandTimeout = 20
        $command.CommandText = "SELECT MAX(x.m) FROM Machines mc CROSS APPLY (SELECT TOP 1 tempo_fine AS m FROM produzione p WHERE p.numero_linea = mc.MachineId ORDER BY tempo_fine DESC) x WHERE mc.MachineId NOT IN ($(Get-ExternalSql))"
        $value = $command.ExecuteScalar()
        if ($value -is [datetime]) { return $value } else { return $null }
    }
    finally {
        $connection.Dispose()
    }
}

# Per StatsViewer line with a lot in the last 3 days (read-only): its last lot
# (time, size) and the bags it made since, from the snapshots of the last 12 h
# (IX_lotto_ora_fine + IX_produzione_linea_fine). Counter steps back or of more
# than 1000 bags in one snapshot (glitches, reloaded states) count 0.
function Get-LotStalls([datetime]$now) {
    $connection = Open-Db
    try {
        $command = $connection.CreateCommand()
        $command.CommandTimeout = 20
        $command.CommandText = @'
WITH last_lot AS (
    SELECT SUBSTRING(l.ID_produzione, 1, 4) AS Line, MAX(l.ora_fine) AS LastLot
    FROM lotto l
    WHERE l.ora_fine >= @lotsFrom AND l.ora_fine <= @lotsTo AND l.dimensione > 0
    GROUP BY SUBSTRING(l.ID_produzione, 1, 4)
),
lt AS (
    SELECT ll.Line, ll.LastLot,
           (SELECT MAX(l.dimensione) FROM lotto l
            WHERE l.ora_fine = ll.LastLot AND SUBSTRING(l.ID_produzione, 1, 4) = ll.Line) AS LotSize
    FROM last_lot ll
    WHERE ll.Line IN (SELECT MachineId FROM Machines WHERE MachineId NOT IN (__EXTERNAL__))
)
SELECT RTRIM(lt.Line) AS Line, lt.LastLot, lt.LotSize, COALESCE(b.Bags, 0) AS Bags
FROM lt
CROSS APPLY (
    SELECT SUM(CASE WHEN d.prev IS NOT NULL AND d.tot > d.prev AND d.tot - d.prev <= 1000
                    THEN d.tot - d.prev ELSE 0 END) AS Bags
    FROM (
        SELECT p.totale_confezioni AS tot,
               LAG(p.totale_confezioni) OVER (PARTITION BY p.ID_produzione ORDER BY p.tempo_fine, p.progressivo) AS prev
        FROM produzione p
        WHERE p.numero_linea = lt.Line
          AND p.tempo_fine >= CASE WHEN lt.LastLot > @snapFrom THEN lt.LastLot ELSE @snapFrom END
          AND p.tempo_fine <= @now
          AND p.totale_confezioni > 0
    ) d
) b
'@.Replace('__EXTERNAL__', (Get-ExternalSql))
        [void]$command.Parameters.AddWithValue('@lotsFrom', $now.AddDays(-3))
        # A weigher clock a few minutes ahead of the server still counts.
        [void]$command.Parameters.AddWithValue('@lotsTo', $now.AddMinutes(10))
        [void]$command.Parameters.AddWithValue('@snapFrom', $now.AddHours(-12))
        [void]$command.Parameters.AddWithValue('@now', $now)
        $table = New-Object System.Data.DataTable
        $reader = $command.ExecuteReader()
        $table.Load($reader)
        return @($table.Rows)
    }
    finally {
        $connection.Dispose()
    }
}

$running = @(Get-Process $ProcessName -ErrorAction SilentlyContinue)

if ($running.Count -gt 0) {
    $now = if ($TestNow) { $TestNow } else { Get-Date }
    $started = ($running | Sort-Object StartTime | Select-Object -Last 1).StartTime

    # --- 2. Running: restart it after a backward counter jump. ---
    try {
        # Only jumps this instance has seen from before to after: an instance
        # started since then never saw the higher lot numbers.
        $jumps = @(Get-CounterJumps $now | Where-Object { $TestNow -or $_.BeforeTime -gt $started })
        if ($jumps.Count -gt 0) {
            foreach ($j in $jumps) {
                Write-Log ('counter jump on {0} at {1:HH:mm:ss}: {2} -> {3} bags' -f $j.Line, $j.AfterTime, $j.BagsBefore, $j.BagsAfter)
            }
            Write-Log "restarting $ProcessName so the lots of that line are stored again"
            Restart-Target $running
            return
        }
    }
    catch {
        # Database down or busy: say so once in a while, never touch StatsViewer.
        $last = Get-Content $Log -Tail 1 -ErrorAction SilentlyContinue
        if ($last -notmatch 'jump check failed') { Write-Log "jump check failed: $($_.Exception.Message)" }
        return
    }

    # --- 4. Running, a line producing, but its lots no longer stored. ---
    try {
        $stalled = @(Get-LotStalls $now | Where-Object {
            $limit = [Math]::Max($LotStallLots * [double]$_.LotSize, $LotStallMinBags)
            # The running instance stored this line's last lot (tests: any).
            ($TestNow -or $_.LastLot -gt $started) -and
            $_.LastLot -lt $now.AddMinutes(-$LotStallMinutes) -and
            [double]$_.Bags -gt $limit
        })
        if ($stalled.Count -gt 0) {
            foreach ($s in $stalled) {
                Write-Log ('no lot stored on {0} since {1:dd/MM HH:mm:ss} although it made {2} bags (lots of {3})' -f $s.Line, $s.LastLot, $s.Bags, $s.LotSize)
            }
            Write-Log "restarting $ProcessName so the lots of that line are stored again"
            Restart-Target $running
            return
        }
    }
    catch {
        $last = Get-Content $Log -Tail 1 -ErrorAction SilentlyContinue
        if ($last -notmatch 'lot check failed') { Write-Log "lot check failed: $($_.Exception.Message)" }
    }

    # --- 3. Running but writing nothing: its SQL connection is dead, restart it. ---
    try {
        # A fresh instance needs a couple of minutes before its first snapshot.
        if ($started -gt $now.AddMinutes(-($StallMinutes + 2))) { return }
        # Nothing to write when no line is connected (lines off, cable out).
        $pids = $running | ForEach-Object { $_.Id }
        $lines = @(Get-NetTCPConnection -State Established -ErrorAction SilentlyContinue |
            Where-Object { $_.OwningProcess -in $pids -and $_.RemotePort -eq 5001 })
        if ($lines.Count -eq 0) { return }
        if ((Get-Service 'MSSQL$SQLEXPRESS' -ErrorAction SilentlyContinue).Status -ne 'Running') { return }
        $lastWrite = Get-LastStatsViewerWrite
        if ($lastWrite -and $lastWrite -gt $now.AddMinutes(-$StallMinutes)) { return }
        $since = if ($lastWrite) { '{0:yyyy-MM-dd HH:mm:ss}' -f $lastWrite } else { 'never' }
        Write-Log ('no snapshot stored since {0} while {1} line(s) are connected and SQL Server runs' -f $since, $lines.Count)
        Write-Log "restarting $ProcessName so it reopens its SQL connection"
        Restart-Target $running
    }
    catch {
        $last = Get-Content $Log -Tail 1 -ErrorAction SilentlyContinue
        if ($last -notmatch 'stall check failed') { Write-Log "stall check failed: $($_.Exception.Message)" }
    }
    return
}

# --- 1. Not running: start it. ---
# Right after logon the Startup shortcut launches StatsViewer itself: give it time,
# two instances would record every line twice.
$session = (Get-Process -Id $PID).SessionId
$explorer = Get-Process explorer -ErrorAction SilentlyContinue |
    Where-Object SessionId -eq $session | Sort-Object StartTime | Select-Object -First 1
if (-not $explorer -or $explorer.StartTime -gt (Get-Date).AddMinutes(-5)) { return }

# Make sure it is really gone and not being restarted by someone.
Start-Sleep -Seconds 20
if (Get-Process $ProcessName -ErrorAction SilentlyContinue) { return }

$crash = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Id = 1000; StartTime = (Get-Date).AddHours(-2) } -ErrorAction SilentlyContinue |
    Where-Object Message -match "$ProcessName\.exe" | Select-Object -First 1
$reason = if ($crash) { 'crashed at {0:HH:mm:ss}' -f $crash.TimeCreated } else { 'not running' }
Write-Log "$ProcessName $reason, starting $Exe"
Start-Target
