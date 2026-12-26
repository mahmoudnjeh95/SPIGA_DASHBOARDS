"""
Builds the SQLite dev database (spiga_dashboards.db) from a real export of
the Stiavelli `stats.dbo.produzione` table (mahmoud_db.csv at the repo root,
';'-separated, as exported from SSMS). The export is real plant data and is
kept out of git: put it there locally, or pass --csv. Without an export, the
demo production of seed_production.py is written instead.

For everyday work use seed.py: it fills the application database too, with
data that match. This script is only for looking at a real export.

The dev DB mirrors what database/stiavelli_compat.sql builds on SQL Server:
  - produzione : the raw Stiavelli snapshot rows (cumulative counters)
  - Machines, Products, Employees, Shifts, Notes, MachineStatusLog
The app turns snapshots into per-hour production itself (ProductionRepository).

By default every timestamp is shifted so the newest snapshot lands "now"
(minus a few minutes): the dashboard's Day/Week/Month views and the
"connected" status (which compare against DateTime.Now) then show data out
of the box. Pass --no-shift to keep the original 2024 dates.

The export was taken with Stiavelli writing a snapshot every 30 min. That
cadence is configurable down to under a minute; --densify N splits every
interval of up to 2 h into N linearly interpolated snapshots (e.g. 60 ->
one every 30 s) to exercise the app at that rate.

Run (from the repo root or this folder):
    python database/generate_seed_data.py [--csv mahmoud_db.csv] [--no-shift] [--densify N] [--fill-month] [--out FILE]
"""
import argparse
import csv
import os
import sqlite3
from datetime import datetime, timedelta

import plant
import seed_production
from plant import MACHINES, SHIFTS, TS_FORMAT
from seed_production import DDL

HERE = plant.HERE
DEFAULT_OUT = os.path.join(HERE, plant.PRODUCTION_FILE)
DEFAULT_CSV = os.path.join(HERE, "..", "mahmoud_db.csv")


def parse_ts(value):
    value = (value or "").strip()
    if not value or value.upper() == "NULL":
        return None
    return datetime.strptime(value[:19], TS_FORMAT)


def as_int(value):
    value = (value or "").strip()
    return None if value == "" or value.upper() == "NULL" else int(value)


def as_float(value):
    value = (value or "").strip()
    return None if value == "" or value.upper() == "NULL" else float(value)


COUNTERS = ["confezioni_sotto_toll", "confezioni_ok", "confezioni_sopra_toll",
            "confezioni_indeterminate", "espulsi_metal"]


def densify(rows, factor):
    """Splits each interval (<= 2 h) between two snapshots of the same
    production into `factor` snapshots, interpolating the cumulative counters,
    then renumbers progressivo in time order."""
    by_production = {}
    for r in rows:
        by_production.setdefault((r["numero_linea"], r["ID_produzione"]), []).append(r)

    out = []
    for snaps in by_production.values():
        snaps.sort(key=lambda r: int(r["progressivo"]))
        out.append(snaps[0])
        for a, b in zip(snaps, snaps[1:]):
            ta, tb = parse_ts(a["tempo_fine"]), parse_ts(b["tempo_fine"])
            if ta and tb and timedelta(0) < tb - ta <= timedelta(hours=2):
                for k in range(1, factor):
                    f = k / factor
                    mid = dict(b)
                    mid["tempo_fine"] = (ta + (tb - ta) * f).strftime(TS_FORMAT)
                    for c in COUNTERS:
                        mid[c] = str(round(int(a[c]) + (int(b[c]) - int(a[c])) * f))
                    # Keep Stiavelli's invariant: total = sum of the categories.
                    mid["totale_confezioni"] = str(sum(int(mid[c]) for c in COUNTERS[:4]))
                    out.append(mid)
            out.append(b)

    out.sort(key=lambda r: (r["tempo_fine"], r["numero_linea"], int(r["progressivo"])))
    for i, r in enumerate(out, start=1):
        r["progressivo"] = str(i)
    return out


def fill_current_month(conn):
    """The export only holds a few distinct days, so the current month is mostly
    empty after the shift. Clone the newest block of days (whole productions,
    with fresh ID_produzione) backwards in block-sized steps until the 1st of
    the month is covered."""
    block_days = 3
    now = datetime.now()
    month_start = now.replace(day=1, hour=0, minute=0, second=0, microsecond=0)
    block_start = (now - timedelta(days=block_days - 1)).replace(hour=0, minute=0, second=0, microsecond=0)
    cols = [r[1] for r in conn.execute("PRAGMA table_info(produzione)")]
    src = conn.execute(
        f"SELECT {','.join(cols)} FROM produzione WHERE tempo_fine >= ? ORDER BY progressivo",
        (block_start.strftime(TS_FORMAT),),
    ).fetchall()
    next_id = conn.execute("SELECT MAX(progressivo) FROM produzione").fetchone()[0] + 1
    idx = {c: i for i, c in enumerate(cols)}

    step = 1
    while block_start - timedelta(days=block_days * (step - 1)) > month_start:
        delta = timedelta(days=block_days * step)
        batch = []
        for row in src:
            row = list(row)
            for c in ("tempo_inizio", "tempo_fine"):
                if row[idx[c]]:
                    shifted = datetime.strptime(row[idx[c]], TS_FORMAT) - delta
                    row[idx[c]] = shifted.strftime(TS_FORMAT)
            if row[idx["tempo_fine"]] < month_start.strftime(TS_FORMAT):
                continue
            row[idx["ID_produzione"]] = f"{row[idx['ID_produzione']]}-d{step}"
            row[idx["progressivo"]] = next_id
            next_id += 1
            batch.append(row)
        conn.executemany(f"INSERT INTO produzione VALUES ({','.join('?' * len(cols))})", batch)
        step += 1


def build(csv_path, out, shift_to_now, densify_factor, fill_month=False):
    with open(csv_path, encoding="utf-8-sig", newline="") as f:
        rows = list(csv.DictReader(f, delimiter=";"))
    if not rows:
        raise SystemExit(f"No rows in {csv_path}")
    if densify_factor > 1:
        rows = densify(rows, densify_factor)

    shift = timedelta(0)
    if shift_to_now:
        latest = max(parse_ts(r["tempo_fine"]) for r in rows if parse_ts(r["tempo_fine"]))
        # Newest snapshot = now. The app's automatic "connected" window is 2.5x
        # the snapshot interval (min 2 min), so with --densify the lines turn
        # "disconnected" a couple of minutes after generation: regenerate, or set
        # ConnectedWindowMinutes in settings.json while testing.
        target = datetime.now().replace(second=0, microsecond=0)
        shift = target - latest

    def ts(value):
        parsed = parse_ts(value)
        return None if parsed is None else (parsed + shift).strftime(TS_FORMAT)

    if os.path.exists(out):
        os.remove(out)
    conn = sqlite3.connect(out)
    conn.executescript(DDL)

    conn.executemany("INSERT INTO Machines VALUES (?,?,?,?,?,1)", MACHINES)
    conn.executemany("INSERT INTO Shifts VALUES (?,?,?,?)", SHIFTS)

    conn.executemany(
        "INSERT INTO produzione VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
        [
            (
                as_int(r["progressivo"]), r["ID_produzione"], r["numero_linea"],
                ts(r["tempo_inizio"]), ts(r["tempo_fine"]), as_int(r["terminata"]),
                r["codice_articolo"], r["operatore"], as_int(r["turno"]), r["linea_produzione"],
                as_int(r["peso_netto_impostato"]), as_float(r["peso_max_registrato"]),
                as_float(r["peso_min_registrato"]), as_int(r["totale_confezioni"]),
                as_int(r["confezioni_sotto_toll"]), as_int(r["confezioni_ok"]),
                as_int(r["confezioni_sopra_toll"]), as_int(r["confezioni_indeterminate"]),
                as_float(r["media_totale"]), as_float(r["deviazione_std"]), as_int(r["espulsi_metal"]),
            )
            for r in rows
        ],
    )

    # Same seeding rule as stiavelli_compat.sql: name = code without zero padding.
    conn.execute(
        """INSERT INTO Products (Code, ProductName, TargetWeightGrams)
           SELECT TRIM(codice_articolo),
                  COALESCE(NULLIF(LTRIM(TRIM(codice_articolo), '0'), ''), TRIM(codice_articolo)),
                  MAX(peso_netto_impostato)
           FROM produzione
           WHERE TRIM(IFNULL(codice_articolo, '')) <> ''
           GROUP BY TRIM(codice_articolo)"""
    )

    conn.execute(
        "INSERT INTO Notes (Content, CreatedByEmployeeId, CreatedAt, IsActive) VALUES (?,?,?,1)",
        ("Base de dev construite a partir de mahmoud_db.csv (export reel de produzione).", 1,
         datetime.now().strftime(TS_FORMAT)),
    )

    if fill_month:
        fill_current_month(conn)

    conn.commit()

    count = conn.execute("SELECT COUNT(*) FROM produzione").fetchone()[0]
    span = conn.execute("SELECT MIN(tempo_fine), MAX(tempo_fine) FROM produzione").fetchone()
    print(f"{out}: {count} snapshots, {span[0]} -> {span[1]} (shift {shift})")
    for machine_id, snapshots in conn.execute(
        """SELECT p.numero_linea, COUNT(*) FROM produzione p
           JOIN Machines m ON m.MachineId = p.numero_linea GROUP BY p.numero_linea ORDER BY 1"""
    ):
        print(f"  {machine_id}: {snapshots} snapshots")
    conn.close()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--csv", default=DEFAULT_CSV, help="produzione export (';'-separated)")
    parser.add_argument("--no-shift", action="store_true", help="keep the original timestamps")
    parser.add_argument("--densify", type=int, default=1, metavar="N",
                        help="interpolate N snapshots per original interval (simulates a faster cadence)")
    parser.add_argument("--fill-month", action="store_true",
                        help="clone the newest days back to the 1st of the current month")
    parser.add_argument("--out", default=DEFAULT_OUT, metavar="FILE", help="database file to write (default: this folder's)")
    args = parser.parse_args()
    if not os.path.exists(args.csv):
        # A fresh clone has no export (it is never in git).
        if args.csv != DEFAULT_CSV:
            raise SystemExit(f"{args.csv} not found")
        print(f"No export at {os.path.abspath(args.csv)}: writing the demo production instead.")
        if os.path.exists(args.out):
            if not seed_production.is_demo(args.out):
                raise SystemExit(f"{args.out} is not a demo database: delete it yourself to replace it.")
            os.remove(args.out)
        seed_production.write(seed_production.build(datetime.now(), 28, 7), args.out)
        print(f"{args.out}: demo production (python database/seed.py also fills the application database)")
        raise SystemExit
    build(os.path.abspath(args.csv), args.out, shift_to_now=not args.no_shift, densify_factor=args.densify,
          fill_month=args.fill_month)
