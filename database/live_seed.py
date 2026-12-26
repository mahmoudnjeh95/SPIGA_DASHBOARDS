"""
Keeps the demo databases of seed.py alive: every CADENCE seconds it appends
one snapshot per line, continuing the line's latest production in `produzione`
(cumulative counters, running average, min/max), plus `lotto` rows, as if the
check-weighers were writing. The only script that does (one at a time on a
database). The dashboard then shows connected lines, moving counters, stops
and changes of format in real time instead of a frozen copy.

Same plant as the history (plant.py). The lines stopped by seed.py restart on
their own (PC03 after 3 minutes, PL02 at its expected return, CC04 at the end
of its cleaning slot); new stops come, whose cause is given a few minutes after
they end, but for some left to qualify; and a line whose production order ends
moves on to the next one. The orders are read, and the causes written, in the
application database beside this one, when there is one.

Start-up fills the gap since the last snapshot (the PC was off, the script was
not running), up to --max-gap hours; beyond that, run seed.py --reset.

Run from the repo root (Ctrl+C stops it):
    python database/live_seed.py [--cadence 60] [--seed N] [--db FILE] [--app-db FILE] [--while-pid PID [PID ...]]
--while-pid: stop when all these processes have exited (run-dev.ps1 passes the app's).
"""
import argparse
import os
import random
import sqlite3
import sys
import time
from datetime import datetime, timedelta

sys.dont_write_bytecode = True  # no __pycache__ beside the database

import plant
import seed_production
from plant import LINES, fmt, parse
from seed_production import CHANGEOVER, Counters

UNQUALIFIED = 0.25              # share of the new stops left without a cause


class Line:
    """One check-weigher: its current production and what it is doing."""

    def __init__(self, line, rnd, row, stopped_until, orders):
        self.line, self.rnd, self.orders = line, rnd, orders
        self.start, self.last = parse(row["tempo_inizio"]), parse(row["tempo_fine"])
        self.received = row["peso_netto_impostato"]
        code = row["codice_articolo"].strip().lstrip("0")
        # The packs follow the article, whatever target the machine receives.
        weights = [a for a in LINES[line]["articles"] if a[0] == code] or LINES[line]["articles"]
        self.article = min(weights, key=lambda a: abs(a[2] - (row["media_totale"] or self.received)))
        # The state is the last snapshot itself: nothing kept apart can go
        # stale and bring back a wrong average.
        self.counters = Counters(row["totale_confezioni"], row["confezioni_sotto_toll"], row["confezioni_ok"],
                                 row["confezioni_sopra_toll"], row["confezioni_indeterminate"], row["espulsi_metal"] or 0,
                                 (row["media_totale"] or 0) * row["totale_confezioni"],
                                 row["peso_min_registrato"], row["peso_max_registrato"])
        self.sigma = row["deviazione_std"]
        self.lot_bags, self.lot_sum = 0, 0.0
        self.stopped_until = stopped_until
        self.stop_from, self.cause = None, None
        self.changing = False
        self.order_end = next((o[1] for o in orders if o[0] <= self.last < o[1]), None)

    def _change(self, t):
        """The next order's article, or the line's next one without an order."""
        following = next((o for o in self.orders if o[1] > t), None)
        articles = LINES[self.line]["articles"]
        if following:
            self.article = next((a for a in articles if a[1:] == (following[2], following[3])), articles[0])
            self.order_end = following[1]
        else:
            self.article = articles[(articles.index(self.article) + 1) % len(articles)]
            self.order_end = t + timedelta(hours=32)
        self.start, self.received = t, self.article[2]
        self.counters, self.sigma = Counters(), round(self.rnd.uniform(1.6, 3.2), 2)

    def step(self, t, minutes):
        """Snapshot at t (minutes since the previous one): (row, lots, causes)."""
        rnd, lots, causes = self.rnd, [], []
        before = t - timedelta(minutes=minutes)
        code, _, weight = self.article
        if self.stopped_until and before >= self.stopped_until:
            if self.stop_from and self.cause and plant.net_minutes(self.stop_from, before) >= plant.STOP_THRESHOLD:
                causes = [(self.line, a, b, self.cause) for a, b in plant.poste_pieces(self.stop_from, before)]
            self.stopped_until = self.stop_from = self.cause = None
            if self.changing:
                self.changing = False
                self._change(before)
                code, _, weight = self.article
        if not self.stopped_until:
            if self.order_end and before >= self.order_end - CHANGEOVER:
                self.stop_from, self.stopped_until, self.changing = before, before + CHANGEOVER, True
                self.cause = "FORMAT" if len(LINES[self.line]["articles"]) > 1 else "NETT"
            elif rnd.random() < LINES[self.line]["stops"] / 60 * minutes:
                micro = rnd.random() < 0.45
                cause, length = ("MICRO", rnd.randint(1, 3)) if micro else plant.pick_cause(rnd)
                self.stop_from, self.stopped_until = before, before + timedelta(minutes=max(length, minutes))
                self.cause = None if micro or rnd.random() < UNQUALIFIED else cause
        bags = 0 if self.stopped_until else seed_production.bags_made(rnd, self.line, weight, before, minutes)
        if bags:
            average = seed_production.pack_average(rnd, self.line, weight)
            self.counters.add(rnd, bags, average, weight)
            if self.line not in plant.NO_LOTS:
                self.lot_bags += bags
                self.lot_sum += average * bags
        rate = LINES[self.line]["rates"][weight][0]
        if self.lot_bags and (self.lot_bags >= rate * 10 or self.stopped_until):
            lots.append((seed_production.production_id(self.line, code, self.start), fmt(t), self.lot_bags,
                         round(self.lot_sum / self.lot_bags, 2)))
            self.lot_bags, self.lot_sum = 0, 0.0
        ended = self.changing and t >= self.stopped_until
        self.last = t
        return (seed_production.snapshot(self.line, code, self.received, self.start, t, self.counters, self.sigma, ended),
                lots, causes)


def read_lines(conn, orders, rnd):
    conn.row_factory = sqlite3.Row
    until = dict(conn.execute("SELECT MachineId, StoppedUntil FROM DemoLiveState").fetchall())
    lines = []
    for line in LINES:
        row = conn.execute("SELECT * FROM produzione WHERE numero_linea = ? ORDER BY tempo_fine DESC, progressivo DESC LIMIT 1",
                           (line,)).fetchone()
        if row:
            lines.append(Line(line, rnd, row, parse(until[line]) if until.get(line) else None, orders.get(line, [])))
    conn.row_factory = None
    return lines


def read_orders(app):
    """line -> [(start, end, product, weight)] of the application database."""
    orders = {}
    if app:
        for line, start, end, product, weight in app.execute(
                "SELECT MachineId, PlannedStart, PlannedEnd, Product, TargetWeightGrams FROM PlanProductionOrders"
                " WHERE Status <> 2 ORDER BY PlannedStart"):
            orders.setdefault(line, []).append((parse(start), parse(end), product, int(weight)))
    return orders


def write(conn, app, lines, rows, lots, causes, rnd):
    for attempt in range(10):                    # the app may be reading
        try:
            with conn:
                conn.executemany(seed_production.SNAPSHOT_SQL, rows)
                conn.executemany("INSERT INTO lotto VALUES (?,?,?,?)", lots)
                conn.executemany("UPDATE DemoLiveState SET StoppedUntil = ? WHERE MachineId = ?",
                                 [(fmt(l.stopped_until) if l.stopped_until else None, l.line) for l in lines])
            break
        except sqlite3.OperationalError as e:
            if "locked" not in str(e) or attempt == 9:
                raise
            time.sleep(0.5)
    if app and causes:
        try:
            with app:
                for line, a, b, cause in causes:
                    # Somebody may have qualified it on the screen meanwhile, or
                    # an older production file is caught up beside a newer
                    # application database: never two causes at once.
                    if app.execute("SELECT 1 FROM PlanStopQualifications WHERE MachineId = ? AND StopStart < ? AND StopEnd > ?",
                                   (line, fmt(b), fmt(a))).fetchone():
                        continue
                    app.execute(
                        "INSERT INTO PlanStopQualifications (MachineId, StopStart, StopEnd, ShiftDate, ShiftId, Team, CauseCode,"
                        " Component, Technician, Comment, IsManual, CreatedAt) VALUES (?,?,?,?,?,?,?,?,?,?,0,?)",
                        (line, fmt(a), fmt(b), fmt(plant.shift_date(a)), plant.shift_of(a), plant.team_at(a), cause,
                         *plant.cause_details(rnd, cause), fmt(b)))
        except sqlite3.OperationalError as e:
            print(f"causes not written: {e}", flush=True)


def alive(pids):
    return pids is None or any(alive_one(p) for p in pids)


def alive_one(pid):
    if os.name == "nt":
        import ctypes
        h = ctypes.windll.kernel32.OpenProcess(0x1000 | 0x00100000, False, pid)  # QUERY_LIMITED | SYNCHRONIZE
        if not h:
            return False
        try:
            return ctypes.windll.kernel32.WaitForSingleObject(h, 0) == 0x102     # WAIT_TIMEOUT = still running
        finally:
            ctypes.windll.kernel32.CloseHandle(h)
    try:
        os.kill(pid, 0)
        return True
    except OSError:
        return False


def run(db, app_db=None, cadence=60, max_gap=48, seed=None, while_pid=None, once=False):
    if not os.path.exists(db) or not seed_production.is_demo(db):
        raise SystemExit(f"{db} is not a demo database: run python database/seed.py first")
    rnd = random.Random(seed)
    conn = sqlite3.connect(db, timeout=30)
    app = sqlite3.connect(app_db, timeout=30) if app_db and os.path.exists(app_db) else None
    lines = read_lines(conn, read_orders(app), rnd)
    now = datetime.now().replace(microsecond=0)

    # Catch up: the snapshots that would have been written while nobody ran this.
    oldest = min(l.last for l in lines)
    if now - oldest > timedelta(hours=max_gap):
        raise SystemExit(f"Last snapshot {oldest:%d/%m %H:%M} is more than {max_gap} h old: run python database/seed.py --reset")
    filled = 0
    for line in lines:
        rows, lots, causes = [], [], []
        # A silent line (disconnected) comes back now, without inventing what
        # it did meanwhile; the others are filled in.
        if line.stopped_until and line.last < line.stopped_until - timedelta(minutes=20) and line.line == "RIC2":
            continue
        minutes = 5 if now - line.last > timedelta(hours=2) else max(1, cadence / 60)
        while line.last + timedelta(minutes=minutes) <= now:
            row, lot, cause = line.step(line.last + timedelta(minutes=minutes), minutes)
            rows.append(row)
            lots += lot
            causes += cause
        write(conn, app, [line], rows, lots, causes, rnd)
        filled += len(rows)
    print(f"{db}: caught up {filled} snapshots to {now:%H:%M:%S}", flush=True)
    if not once:
        print(f"live every {cadence} s (Ctrl+C to stop)", flush=True)
        try:
            follow(conn, app, lines, cadence, while_pid, rnd)
        except KeyboardInterrupt:
            pass
        print("live seed stopped")
    conn.close()
    if app:
        app.close()


def follow(conn, app, lines, cadence, while_pid, rnd):
    next_tick = time.monotonic() + cadence
    while alive(while_pid):
        time.sleep(max(0.0, min(1.0, next_tick - time.monotonic())))
        if time.monotonic() < next_tick:
            continue
        next_tick += cadence
        t = datetime.now().replace(microsecond=0)
        rows, lots, causes = [], [], []
        for line in lines:
            if line.line == "RIC2" and line.stopped_until and t < line.stopped_until:
                continue                         # still disconnected
            minutes = (t - line.last).total_seconds() / 60
            if minutes > 10:                     # back from a silence
                line.stopped_until, minutes = None, cadence / 60
            row, lot, cause = line.step(t, minutes)
            rows.append(row)
            lots += lot
            causes += cause
        write(conn, app, lines, rows, lots, causes, rnd)
        running = sum(1 for l in lines if not l.stopped_until)
        print(f"{t:%H:%M:%S}  {len(rows)} snapshots, {len(lots)} lots, {running}/{len(lines)} lines running", flush=True)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--cadence", type=int, default=60, metavar="SEC", help="seconds between snapshots (default 60)")
    ap.add_argument("--max-gap", type=float, default=48, metavar="H", help="longest gap filled at start-up (hours)")
    ap.add_argument("--seed", type=int, default=None, help="random seed (default: different each run)")
    ap.add_argument("--db", default=os.path.join(plant.HERE, plant.PRODUCTION_FILE), metavar="FILE",
                    help="database to keep alive (default: database/spiga_dashboards.db; e.g. the one beside an installed app)")
    ap.add_argument("--app-db", default=None, metavar="FILE",
                    help=f"application database (default: {plant.APPLICATION_FILE} beside --db)")
    ap.add_argument("--while-pid", type=int, nargs="+", default=None, metavar="PID", help="stop when these processes have all exited")
    ap.add_argument("--once", action="store_true", help="only fill the gap up to now, then stop")
    args = ap.parse_args()
    app_db = args.app_db or os.path.join(os.path.dirname(os.path.abspath(args.db)), plant.APPLICATION_FILE)
    run(args.db, app_db, args.cadence, args.max_gap, args.seed, args.while_pid, args.once)


if __name__ == "__main__":
    main()
