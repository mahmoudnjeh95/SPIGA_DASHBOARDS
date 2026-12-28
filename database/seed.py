"""
Fills the two development databases (SQLite) with a fictional plant, coherent
and up to this minute, so that every working screen has something to show:

    python database/seed.py                  # both databases, beside this script
    python database/seed.py --reset          # again, replacing the existing ones
    python database/seed.py --live           # then keep the lines producing
    python database/seed.py --out-dir DIR    # somewhere else
    python database/seed.py --if-missing     # only if there is no application
                                             # database yet (run-dev.ps1)

  spiga_dashboards.db  the production (Stiavelli and Ricciarelli tables)
  spiga_suivi.db       the application (accounts, staff, pointage, planning,
                       waste, settings, audit), at the current version

Stop the application first. SQLite only, on purpose: nothing here can write to
the SQL Server of the plant. An existing application database is never replaced
without --reset, and the accounts, whose password is printed at the end, are
for development only. The same --seed on the same minute gives the same data.
"""
import argparse
import os
import shutil
import sqlite3
import tempfile
from datetime import datetime, timedelta

import plant
import seed_application
import seed_production
import seed_staff
from seed_production import Stop

SQLITE_HEADER = b"SQLite format 3\0"
OLD_HOURS = 48


def refuse(message):
    raise SystemExit("Refusé : " + message)


def check_folder(folder):
    """Only a folder of this PC, and only SQLite files in it."""
    if "://" in folder or ";" in folder or "=" in folder:
        refuse(f"« {folder} » n'est pas un dossier. Ce script n'écrit que des fichiers SQLite, jamais SQL Server.")
    if not os.path.isdir(folder):
        os.makedirs(folder)
    for name in (plant.PRODUCTION_FILE, plant.APPLICATION_FILE):
        path = os.path.join(folder, name)
        if not os.path.exists(path):
            continue
        with open(path, "rb") as f:
            header = f.read(16)
        if header and header != SQLITE_HEADER:
            refuse(f"{path} n'est pas une base SQLite.")


def check_existing(production, application, reset):
    if reset:
        return
    if os.path.exists(application):
        refuse(f"{application} existe déjà (comptes, saisies). Ajoutez --reset pour la remplacer.")
    if os.path.exists(production) and os.path.getsize(production) and not seed_production.is_demo(production):
        refuse(f"{production} n'a pas été faite par ce script. Ajoutez --reset pour la remplacer.")


def warn_if_old(production):
    """The data kept may be too old for the screens: say how to renew them."""
    if not os.path.exists(production) or not seed_production.is_demo(production):
        return
    conn = sqlite3.connect(production)
    last = conn.execute("SELECT MAX(tempo_fine) FROM produzione").fetchone()[0]
    conn.close()
    if last is None or datetime.now() - plant.parse(last) >= timedelta(hours=OLD_HOURS):
        print(f"Données de production anciennes (dernier relevé : {last or 'aucun'}). "
              "Pour tout refaire, comptes et saisies compris : --reset (run-dev.ps1 : -Reseed).")


def keep_copy(application):
    """The accounts and entries typed since the last seed, in case."""
    if os.path.exists(application):
        copy = os.path.join(tempfile.gettempdir(), f"spiga_suivi.before-reseed-{datetime.now():%Y%m%d-%H%M%S}.db")
        shutil.copy2(application, copy)
        print(f"Ancienne base de l'application gardée dans {copy}")


def replace(new, path):
    try:
        os.replace(new, path)
    except PermissionError:
        refuse(f"{path} est ouverte : fermez l'application, puis relancez.")
    # Journals of the file that was there: they would corrupt the new one.
    for suffix in ("-wal", "-shm", "-journal"):
        if os.path.exists(path + suffix):
            os.remove(path + suffix)


def imagine(now, days, seed, ahead=5):
    """The plant up to `now`, nothing written yet."""
    # The staff and the maintenance first: an absent conducteur nobody
    # replaced and a preventive maintenance stop the line.
    start = plant.midnight(now) - timedelta(days=days)
    staff = seed_staff.Staff(now, start, seed)
    maintenance = seed_application.Maintenance(now, start, seed)
    absent = [Stop(line, at, at + timedelta(minutes=20), "OPERATEUR",
                   comment="Conducteur absent, attente d'un remplaçant") for line, at in staff.uncovered]
    return seed_production.build(now, days, seed, maintenance.stops + absent, ahead), staff, maintenance


def build(folder, days, seed, reset, now=None):
    now = (now or datetime.now()).replace(second=0, microsecond=0)
    production = os.path.join(folder, plant.PRODUCTION_FILE)
    application = os.path.join(folder, plant.APPLICATION_FILE)
    check_folder(folder)
    check_existing(production, application, reset)

    history, staff, maintenance = imagine(now, days, seed)

    # Beside the real files, then swapped in: a seed that fails leaves the
    # databases as they were.
    new_production, new_application = production + ".new", application + ".new"
    try:
        for path in (new_production, new_application):
            if os.path.exists(path):
                os.remove(path)
        seed_production.write(history, new_production)
        seed_application.write(new_application, history, staff, maintenance, seed)
        replace(new_production, production)
        replace(new_application, application)
    finally:
        for path in (new_production, new_application):
            if os.path.exists(path):
                os.remove(path)
    return production, application, history


def summary(production, application, history):
    conn = sqlite3.connect(application)
    count = lambda table: conn.execute(f"SELECT COUNT(*) FROM {table}").fetchone()[0]
    print(f"{production}\n  {len(history.snapshots)} relevés, {len(history.lots)} lots, "
          f"du {history.start:%d/%m/%Y} au {history.now:%d/%m/%Y %H:%M}")
    print(f"{application}")
    for label, table in (("comptes", "Users"), ("personnes", "StaffEmployees"), ("feuilles de pointage", "AttendanceSheets"),
                         ("ordres de fabrication", "PlanProductionOrders"), ("arrêts qualifiés", "PlanStopQualifications"),
                         ("saisies de déchets", "WasteEntries"), ("lignes d'audit", "AuditLog")):
        print(f"  {count(table)} {label}")
    logins = [r[0] for r in conn.execute("SELECT Login FROM Users ORDER BY Id")]
    conn.close()
    print(f"\nComptes de développement (mot de passe {seed_application.PASSWORD}) :\n  {', '.join(logins)}")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--reset", action="store_true", help="replace the existing databases")
    parser.add_argument("--if-missing", action="store_true",
                        help="do nothing if there is already an application database: its accounts and entries are kept")
    parser.add_argument("--live", action="store_true", help="then add a snapshot per line every minute (Ctrl+C stops)")
    parser.add_argument("--out-dir", default=plant.HERE, metavar="DIR", help="folder of the two files (default: database/)")
    parser.add_argument("--days", type=int, default=45, help="days of history, 20 to 120 (default 45)")
    parser.add_argument("--seed", type=int, default=7, help="random seed")
    args = parser.parse_args()
    if not 20 <= args.days <= 120:
        parser.error("--days: 20 to 120")
    production = os.path.join(args.out_dir, plant.PRODUCTION_FILE)
    application = os.path.join(args.out_dir, plant.APPLICATION_FILE)
    if args.if_missing and not args.reset and os.path.exists(application):
        print(f"{application} : gardée, avec ses comptes et ses saisies.")
        warn_if_old(production)
    else:
        if args.reset:
            check_folder(args.out_dir)
            keep_copy(application)
        _, _, history = build(args.out_dir, args.days, args.seed, args.reset)
        summary(production, application, history)
    if args.live:
        import live_seed
        live_seed.run(production, application)


if __name__ == "__main__":
    main()
