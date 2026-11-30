# StatsViewer watchdog

Copy of the script the scheduled task **"SPIGA - StatsViewer watchdog"** runs every minute on the server (`C:\ProgramData\SpigaWatchdog\StatsViewerWatchdog.ps1`, task as Administrateur, interactive, run level Limited).

It keeps Stiavelli StatsViewer recording:

1. starts it when it is not running;
2. restarts it after a backward jump of a line's bag counter;
3. restarts it when nothing was stored for 5 min while SQL Server runs and lines are connected;
4. restarts it when a line keeps producing but none of its lots is stored (a weigher panel that reboots resets its lot number; PL03, 29/11/2026).

PC01, RIC1 and RIC2 are written by the SPIGA collectors, not StatsViewer: every check leaves them out.

Test without touching StatsViewer: `.\StatsViewerWatchdog.ps1 -DryRun [-TestNow '2026-11-29 09:00']`.

Install: copy over the live script from an elevated prompt (keep a `.bak` of the old one). The log `statsviewer-watchdog.log` must be writable by Users (the task runs Limited). Never start StatsViewer elevated: the task cannot close an elevated instance.
