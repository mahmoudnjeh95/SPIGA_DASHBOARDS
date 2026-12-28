"""
The data of the hosted demonstration (Spiga:Demo, deploy/Deploy-SpigaDemo.ps1):
the fictional plant of seed.py up to now, and what happens to it during the
next weeks. The server has no Python: everything is worked out here, and the
site only plays each row when its time comes (DemoPlayer.cs).

    python database/demo_package.py --out demo-data.zip [--now "2026-12-28 22:00"] [--days 45] [--ahead 21]

In the archive:
  spiga_dashboards.db, spiga_suivi.db   the two databases, as seed.py makes them
  demo-timeline.db                      what comes after:
      produzione, lotto                 rows to copy at their tempo_fine / ora_fine
      DemoStep, DemoSql                 statements for the application database,
                                        numbered in the order of their time
  stamp.txt                             which package this is

--now is the local time of the plant: a build machine is on UTC. No name nor
figure is real. Nothing here can write to a SQL Server.
"""
import argparse
import json
import os
import random
import sqlite3
import sys
import tempfile
import uuid
import zipfile
from collections import defaultdict
from datetime import datetime, timedelta

sys.dont_write_bytecode = True

import live_seed
import plant
import seed
import seed_application
import seed_production
import seed_staff
from plant import LINES, fmt

MINUTE = timedelta(minutes=1)
DAY = timedelta(days=1)
WORKSTATION = seed_application.WORKSTATION

# Every day, so that whoever opens the demonstration finds something going on:
# (line, hour, minute, minutes stopped, cause, component, comment). A cause
# given during the stop with its expected return (panne), or none at first.
PANNES = [
    ("PL02", 7, 40, 45, "MECA", "Mâchoires de soudure", "Résistance de soudure HS, remplacement en cours"),
    ("PC02", 9, 10, 40, "ELEC", "Capteur", "Cellule de détection en défaut, remplacement en cours"),
    ("CC03", 10, 30, 45, "MECA", "Convoyeur", "Courroie à retendre, intervention en cours"),
    ("PL01", 11, 50, 40, "PNEU", "Vérin", "Fuite d'air sur le vérin, joint à changer"),
    ("CC02", 14, 40, 45, "MECA", "Doseur / peseuse", "Doseur bloqué, démontage en cours"),
    ("PC01", 16, 10, 40, "ELEC", "Moteur", "Variateur en défaut, réarmement en cours"),
    ("PL03", 18, 0, 45, "MECA", "Tapis", "Tapis déchiré, remplacement en cours"),
    ("RIC1", 20, 15, 40, "ELEC", "Automate", "Automate en défaut, redémarrage en cours"),
]
UNEXPLAINED = [("PC03", 8, 25, 18), ("CC01", 9, 25, 16), ("PL03", 10, 5, 18), ("PC01", 11, 15, 16), ("CC02", 12, 5, 18),
               ("PC03", 13, 0, 16), ("RIC1", 14, 55, 18), ("CC01", 15, 45, 16), ("PL02", 16, 35, 18), ("PC02", 17, 25, 16),
               ("CC03", 19, 5, 18)]
CLEANING = ("CC04", 10, 0, 90)        # a slot of the Planification


class Steps:
    """The statements for the application database, each at its time."""

    def __init__(self):
        self.rows = []

    def add(self, at, sql, key=None, **args):
        """key: the number given to the inserted row is kept under this name,
        for the statements that follow it (table DemoKeys)."""
        self.rows.append((fmt(at), len(self.rows), key, sql, args))

    def log(self, at, login, module, action, target, details="", old=None, new=None, key=None):
        """The audit trail. key: only if that row was written, its number after the target."""
        if key:
            self.add(at, "INSERT INTO AuditLog (At, UserLogin, Module, Action, Target, Details, OldValue, NewValue, Workstation)"
                         " SELECT @at, @login, @module, @action, @target || Id, @details, @old, @new, @workstation FROM DemoKeys WHERE Key = @k",
                     at=fmt(at), login=login, module=module, action=action, target=target, details=details, old=old, new=new,
                     workstation=WORKSTATION, k=key)
        else:
            self.add(at, "INSERT INTO AuditLog (At, UserLogin, Module, Action, Target, Details, OldValue, NewValue, Workstation)"
                         " VALUES (@at, @login, @module, @action, @target, @details, @old, @new, @workstation)",
                     at=fmt(at), login=login, module=module, action=action, target=target, details=details, old=old, new=new,
                     workstation=WORKSTATION)


# ---------- the production ----------

class Scene:
    def __init__(self, line, start, minutes, cause=None, component=None, comment=None):
        self.line, self.start, self.end = line, start, start + timedelta(minutes=minutes)
        self.cause, self.component, self.comment = cause, component, comment
        self.since = None              # played: when the line really stopped


def scenes(now, end, slots):
    """line -> its scenes in order. slots: the stops of the Planification."""
    found = [Scene(line, at, minutes) for line, at, minutes in slots]
    day = plant.midnight(now)
    while day < end:
        for line, h, m, minutes, *said in PANNES:
            found.append(Scene(line, day + timedelta(hours=h, minutes=m), minutes, *said))
        for line, h, m, minutes in UNEXPLAINED:
            found.append(Scene(line, day + timedelta(hours=h, minutes=m), minutes, "?"))
        day += DAY
    by_line = defaultdict(list)
    for s in sorted(found, key=lambda s: s.start):
        if s.start > now + timedelta(minutes=30):
            by_line[s.line].append(s)
    return by_line


def play_production(production, application, now, end, script, rnd):
    """(snapshots, lots, causes given, stops left without one, kg per poste)"""
    conn, app = sqlite3.connect(production), sqlite3.connect(application)
    lines = live_seed.read_lines(conn, live_seed.read_orders(app), rnd)
    conn.close()
    app.close()
    rows, lots, causes, silent = [], [], [], []
    kg = defaultdict(float)
    for line in lines:
        waiting = list(script.get(line.line, []))
        if line.order_end is None:      # it runs without an order until the next one
            line.order_end = next((o[0] for o in line.orders if o[0] > line.last), None)
        # RIC2 is disconnected when the package is made: it comes back.
        if line.stopped_until and line.stopped_until - line.last > timedelta(minutes=20) and line.line == "RIC2":
            line.last, line.stopped_until = line.stopped_until, None
        t = line.last
        while t + MINUTE <= end:
            before, t = t, t + MINUTE
            while waiting and waiting[0].end <= before:
                waiting.pop(0)
            if waiting and waiting[0].start <= before and not line.stopped_until:
                scene = waiting.pop(0)
                scene.since = before
                line.stop_from, line.stopped_until, line.cause = before, scene.end, None
            was, made, scripted = line.stopped_until, line.counters.tot, line.stop_from
            row, lot, cause = line.step(t, 1)
            started = line.stopped_until if line.stopped_until != was else None
            if started and line.stop_from != scripted and line.cause is None \
                    and plant.net_minutes(before, started) >= plant.STOP_THRESHOLD:
                silent += [(line.line, a, b) for a, b in plant.poste_pieces(before, started)]
            bags = line.counters.tot - made
            if bags > 0:
                kg[line.line, plant.shift_date(before), plant.shift_of(before)] += bags * line.article[2] / 1000
            rows.append(row)
            lots += lot
            causes += cause
    # A quick start after the package was made must not find a hole.
    return [r for r in rows if r[3] > fmt(now)], [l for l in lots if l[1] > fmt(now)], causes, silent, kg


# ---------- the causes of the stops ----------

QUALIFY = ("INSERT INTO PlanStopQualifications (MachineId, StopStart, StopEnd, ShiftDate, ShiftId, Team, CauseCode, Component,"
           " Technician, Comment, IsManual, CreatedAt, ExpectedEnd)"
           " SELECT @machine, @start, @end, @day, @shift, @team, @cause, @component, @technician, @comment, 0, @at, @expected"
           # Somebody may have given it on the screen meanwhile.
           " WHERE NOT EXISTS (SELECT 1 FROM PlanStopQualifications WHERE MachineId = @machine AND StopStart < @end AND StopEnd > @start)")


def qualify(steps, at, line, a, b, cause, details, key=None, expected=None):
    component, technician, comment = details
    steps.add(at, QUALIFY, key=key, machine=line, start=fmt(a), end=fmt(b), day=fmt(plant.shift_date(a)), shift=plant.shift_of(a),
              team=plant.team_at(a), cause=cause, component=component, technician=technician, comment=comment, at=fmt(at),
              expected=fmt(expected) if expected else None)


def give_causes(steps, causes, silent, script, rnd):
    for line, a, b, cause in causes:
        qualify(steps, b + timedelta(minutes=rnd.randint(2, 40)), line, a, b, cause, plant.cause_details(rnd, cause))
    # Left to qualify for the rest of the day, then done.
    late = [(line, a, b, b + timedelta(hours=rnd.uniform(9, 20))) for line, a, b in silent]
    for found in script.values():
        for s in found:
            if s.since is None or s.cause is None:
                continue
            if s.cause == "?":
                late.append((s.line, s.since, s.end, s.end + timedelta(hours=rnd.choice([1, 2, 9, 14, 20]))))
                continue
            key = f"stop:{s.line}:{fmt(s.since)}"
            said = s.since + timedelta(minutes=6)
            technician = rnd.choice(plant.TECHNICIANS)
            qualify(steps, said, s.line, s.since, said, s.cause, (s.component, technician, s.comment), key, s.end)
            steps.log(said, "maint", "maintenance", "Qualification d'arrêt : création", "Qualification d'arrêt n°", key=key,
                      new=f"Machine : {s.line} · Début : {s.since:%d/%m/%Y %H:%M} · Cause : {s.cause} · Technicien : {technician}")
            steps.add(s.end + MINUTE, "UPDATE PlanStopQualifications SET StopEnd = @end WHERE StopEnd < @end AND StopStart = @start"
                                      " AND Id = (SELECT Id FROM DemoKeys WHERE Key = @k)", end=fmt(s.end), start=fmt(s.since), k=key)
    for line, a, b, at in late:
        cause = rnd.choice(["REGLAGE", "EMBALL", "MATIERE", "QUALITE", "NETT"])
        qualify(steps, at, line, a, b, cause, plant.cause_details(rnd, cause))


# ---------- planning ----------

EVENT = ("INSERT INTO PlanMaintenanceEvents (PlanId, MachineId, Task, PlannedStart, DurationMinutes, Status, Kind)"
         " SELECT @plan, @machine, @task, @start, @minutes, 0, @kind WHERE NOT EXISTS (SELECT 1 FROM PlanMaintenanceEvents"
         " WHERE MachineId = @machine AND Task = @task AND PlannedStart = @start)")


def plan(steps, maintenance, history, now, end, rnd):
    """The maintenance goes on, the orders are closed. Returns the slots
    during which a line is stopped: (line, start, minutes)."""
    slots = []

    def close(line, task, at, minutes, technician):
        done = at + timedelta(minutes=minutes)
        steps.add(done, "UPDATE PlanMaintenanceEvents SET Status = 1, DoneAt = @done, Technician = @technician"
                        " WHERE MachineId = @machine AND Task = @task AND PlannedStart = @start AND Status = 0",
                  done=fmt(done), technician=technician, machine=line, task=task, start=fmt(at))
        return done

    def add(at, number, line, task, minutes, kind):
        steps.add(max(now, at - 7 * DAY), EVENT, plan=number, machine=line, task=task, start=fmt(at), minutes=minutes, kind=kind)

    for _, line, task, at, minutes, status, _, _, _, kind, _ in maintenance.events:
        if status == 0 and at > now:
            slots.append((line, at, minutes))
            if maintenance_plan(maintenance, line, task) is None:
                close(line, task, at, minutes, None if kind else rnd.choice(plant.TECHNICIANS))
    for number, (line, task, kind, days, bags, minutes, last) in enumerate(maintenance.plans, 1):
        if kind == 1:
            rate = next(iter(LINES[line]["rates"].values()))[0] * LINES[line]["speed"] * 0.9 * 1440
            every = timedelta(days=max(1, int(bags / rate)))
        else:
            every = timedelta(days=days)
        at = last + every
        if at <= now:
            continue                    # overdue on purpose: it stays so
        while at < end:
            add(at, number, line, task, minutes, 0)
            done = close(line, task, at, minutes, rnd.choice(plant.TECHNICIANS))
            steps.add(done, "UPDATE PlanMaintenancePlans SET LastDoneAt = @done WHERE Id = @plan AND (LastDoneAt IS NULL OR LastDoneAt < @done)",
                      done=fmt(done), plan=number)
            slots.append((line, at, minutes))
            at += every
    line, h, m, minutes = CLEANING
    day = plant.midnight(now)
    while day < end:
        at = day + timedelta(hours=h, minutes=m)
        if at > now + timedelta(hours=1):
            add(at, None, line, "Nettoyage planifié", minutes, 1)
            close(line, "Nettoyage planifié", at, minutes, None)
            slots.append((line, at, minutes))
        day += DAY
    for o in history.orders:
        if o.has_order and o.status == 0 and now < o.end <= end:
            steps.add(o.end + 5 * MINUTE, "UPDATE PlanProductionOrders SET Status = 1 WHERE OrderNo = @number AND Status = 0", number=o.number)
    return sorted(set(slots), key=lambda s: s[1])


def maintenance_plan(maintenance, line, task):
    return next((p for p in maintenance.plans if p[0] == line and p[1] == task), None)


# ---------- waste ----------

def waste(steps, kg, now, end, rnd):
    reasons = defaultdict(list)
    for kind, label in seed_application.waste_reasons():
        if label != "Autre":
            reasons[kind].append(label)
    day, count = plant.shift_date(now), 0
    while day <= plant.shift_date(end):
        for shift in (1, 2, 3):
            begin = plant.shift_start(day, shift)
            if begin < now or begin + timedelta(hours=8) > end:
                continue
            team = plant.team_on(day, shift)
            made = {line: kg.get((line, day, shift), 0) for line in LINES}
            entries = []
            lines = [l for l, v in made.items() if v > 500]
            for line in rnd.sample(lines, min(5, len(lines))):
                entries.append(("Emballage", plant.SECTOR_OF[line], line, round(made[line] * rnd.uniform(0.002, 0.008), 1),
                                "oper." + team[-1].lower(), seed_staff.chef_login(team)))
            sector = rnd.choice(["Couscous", "Pate courte", "Pate longue"])
            total = sum(v for l, v in made.items() if plant.SECTOR_OF[l] == sector)
            if total > 500:
                entries.append(("Produit", sector, None, float(round(total * rnd.uniform(0.003, 0.012))), seed_staff.chef_login(team), "prod"))
            for kind, sector, line, quantity, by, validator in entries:
                count += 1
                at = begin + timedelta(minutes=rnd.uniform(30, 470))
                enter(steps, f"waste:{count}", kind, day, shift, team, sector, line, quantity, rnd.choice(reasons[kind]), at, by,
                      validator, at + timedelta(minutes=rnd.randint(20, 150)), sent_back=count % 60 == 30)
        day += DAY


REVISION = "INSERT INTO WasteRevisions (EntryId, Version, At, UserLogin, Action, Status, Snapshot, Note)"


def enter(steps, key, kind, day, shift, team, sector, line, quantity, reason, at, by, validator, done, sent_back):
    text = f"{line or sector} · {f'{quantity:g}'.replace('.', ',')} kg · {reason}"
    steps.add(at, "INSERT INTO WasteEntries (Kind, ProductionDate, ShiftId, Team, Sector, MachineId, Quantity, Unit, Reason, Comment,"
                  " Status, CreatedBy, CreatedAt, Version) VALUES (@kind, @day, @shift, @team, @sector, @machine, @quantity, 'kg', @reason,"
                  " '', 'Brouillon', @by, @at, 1)", key=key,
              kind=kind, day=fmt(day), shift=shift, team=team, sector=sector, machine=line, quantity=quantity, reason=reason, by=by, at=fmt(at))
    steps.add(at, REVISION + " SELECT Id, 1, @at, @by, 'Saisie créée', 'Brouillon', @text, '' FROM DemoKeys WHERE Key = @k",
              at=fmt(at), by=by, text=text, k=key)
    steps.log(at, by, "saisie-dechets", "Saisie créée", "Saisie n°", new=text, key=key)
    # Only as long as nobody touched it on the screens.
    untouched = " WHERE Status = 'Brouillon' AND Version = 1 AND Id = (SELECT Id FROM DemoKeys WHERE Key = @k)"
    ours = " FROM WasteEntries w JOIN DemoKeys d ON d.Id = w.Id AND d.Key = @k WHERE w.Version = 2 AND w.UpdatedAt = @at AND w.UpdatedBy = @by"
    note = "Quantité à vérifier avec le bon de pesée" if sent_back else ""
    action, status = ("Saisie renvoyée à l'auteur", "Renvoyee") if sent_back else ("Saisie validée", "Validee")
    if sent_back:
        steps.add(done, "UPDATE WasteEntries SET Status = 'Renvoyee', Version = 2, UpdatedBy = @by, UpdatedAt = @at, ReturnedBy = @by,"
                        " ReturnedAt = @at, ReturnComment = @note" + untouched, by=validator, at=fmt(done), note=note, k=key)
    else:
        steps.add(done, "UPDATE WasteEntries SET Status = 'Validee', Version = 2, UpdatedBy = @by, UpdatedAt = @at, ValidatedBy = @by,"
                        " ValidatedAt = @at" + untouched, by=validator, at=fmt(done), k=key)
    steps.add(done, REVISION + " SELECT w.Id, 2, @at, @by, @action, @status, @text, @note" + ours,
              at=fmt(done), by=validator, action=action, status=status, text=text, note=note, k=key)
    steps.add(done, "INSERT INTO AuditLog (At, UserLogin, Module, Action, Target, Details, OldValue, NewValue, Workstation)"
                    " SELECT @at, @by, 'saisie-dechets', @action, 'Saisie n°' || w.Id, @note, @text, @text, @workstation" + ours,
              at=fmt(done), by=validator, action=action, text=text, note=note, workstation=WORKSTATION, k=key)


# ---------- pointage ----------

def pointage(steps, staff, now, end, rnd):
    """Each poste is pointed when it ends: the one in progress is left to
    whoever shows the screen."""
    first, last = plant.shift_date(now) - DAY, plant.shift_date(end)
    for e in staff.employees:
        if e.id in staff.special:
            continue
        day = first + timedelta(days=rnd.randint(2, 70))
        while day <= last:
            code, length = rnd.choice([("A", 1), ("A", 1), ("M", rnd.randint(2, 5)), ("C", rnd.randint(4, 8)), ("AT", rnd.randint(5, 10))])
            for i in range(length):
                staff.absent[e.id, day + i * DAY] = code
            day += timedelta(days=length + rnd.randint(20, 80))
    day = first
    while day <= last:
        for shift in (1, 2, 3):
            over = plant.shift_start(day, shift) + timedelta(hours=8)
            if not now < over <= end:
                continue
            sheet = seed_staff.Sheet(day, shift, plant.team_on(day, shift), "Validee")
            for e in staff.employees:
                if e.in_team(day, sheet.team):
                    sheet.lines.append(staff._line(sheet, e, (), (), {}, {}))
            staff._permute(sheet)
            staff._cover(sheet)
            staff._sign(sheet, 1)
            point(steps, sheet, over + MINUTE)
        day += DAY


def point(steps, s, at):
    key = f"sheet:{s.day:%Y%m%d}:{s.shift}"
    (saved, by, *_), (valid, validator, *_) = s.revisions[0], s.revisions[1]
    # Pointed on the screens in the meantime: that one stays, without these.
    steps.add(at, "INSERT INTO AttendanceSheets (ProductionDate, ShiftId, Team, Status, Version, CreatedBy, CreatedAt, UpdatedBy, UpdatedAt,"
                  " ValidatedBy, ValidatedAt) SELECT @day, @shift, @team, 'Validee', 2, @by, @saved, @validator, @valid, @validator, @valid"
                  " WHERE NOT EXISTS (SELECT 1 FROM AttendanceSheets WHERE ProductionDate = @day AND ShiftId = @shift AND Team = @team)",
              key=key, day=fmt(s.day), shift=s.shift, team=s.team, by=by, saved=fmt(saved), validator=validator, valid=fmt(valid))
    for l in s.lines:
        steps.add(at, "INSERT INTO AttendanceLines (SheetId, EmployeeId, FullName, Function, HomeTeam, IsRenfort, Status, Absence, EntryAt,"
                      " ExitAt, MachineId, LineId, ReplacesEmployeeId, ActingFunction, ActingMachineId, ActingLineId, ActingFrom)"
                      " SELECT Id, @employee, @name, @function, @home, @renfort, @status, @absence, @entry, @exit, @machine, @line, @replaces,"
                      " @actingFunction, @actingMachine, @actingLine, @actingFrom FROM DemoKeys WHERE Key = @k",
                  employee=l.employee.id, name=l.employee.name, function=l.function, home=l.home, renfort=int(l.renfort), status=l.status,
                  absence=l.absence, entry=fmt(l.entry) if l.entry else None, exit=fmt(l.exit) if l.exit else None, machine=l.machine,
                  line=l.line, replaces=l.replaces, actingFunction=l.acting[0], actingMachine=l.acting[1], actingLine=l.acting[2],
                  actingFrom=fmt(l.acting[3]) if l.acting[3] else None, k=key)
    target = f"{s.day:%d/%m/%Y} · {dict((x[0], x[1]) for x in plant.SHIFTS)[s.shift]} · {s.team}"
    for i, (when, login, action, changes, note) in enumerate(s.revisions):
        steps.add(at, "INSERT INTO AttendanceRevisions (SheetId, Version, At, UserLogin, Action, Changes, Note)"
                      " SELECT Id, @version, @when, @login, @action, @changes, @note FROM DemoKeys WHERE Key = @k",
                  version=i + 1, when=fmt(when), login=login, action=action, changes=changes, note=note, k=key)
        steps.add(at, "INSERT INTO AuditLog (At, UserLogin, Module, Action, Target, Details, NewValue, Workstation)"
                      " SELECT @when, @login, 'pointage', @action, @target, @note, @changes, @workstation FROM DemoKeys WHERE Key = @k",
                  when=fmt(when), login=login, action=action, target=target, note=note, changes=changes, workstation=WORKSTATION, k=key)


# ---------- the archive ----------

def write_timeline(path, now, end, rows, lots, steps):
    conn = sqlite3.connect(path)
    try:
        conn.executescript(seed_production.DDL + seed_production.DEMO_DDL + """
CREATE TABLE DemoSql (Id INTEGER PRIMARY KEY, Sql TEXT NOT NULL);
CREATE TABLE DemoStep (Id INTEGER PRIMARY KEY, At TEXT NOT NULL, Key TEXT NULL, SqlId INTEGER NOT NULL, Args TEXT NOT NULL);
CREATE TABLE DemoSpan (StartAt TEXT NOT NULL, EndAt TEXT NOT NULL);
CREATE INDEX IX_produzione_fine ON produzione(tempo_fine);
DROP INDEX IX_produzione_linea_fine;
""")
        rows.sort(key=lambda r: (r[3], r[1]))
        conn.executemany(seed_production.SNAPSHOT_SQL, rows)
        conn.executemany("INSERT INTO lotto VALUES (?,?,?,?)", sorted(lots, key=lambda l: l[1]))
        texts = {}
        for at, _, key, sql, args in sorted(s for s in ((r[0], r[1], r[2], r[3], r[4]) for r in steps.rows) if s[0] <= fmt(end)):
            if sql not in texts:
                texts[sql] = len(texts) + 1
                conn.execute("INSERT INTO DemoSql VALUES (?,?)", (texts[sql], sql))
            conn.execute("INSERT INTO DemoStep (At, Key, SqlId, Args) VALUES (?,?,?,?)", (at, key, texts[sql], json.dumps(args, ensure_ascii=False)))
        conn.execute("INSERT INTO DemoSpan VALUES (?,?)", (fmt(now), fmt(end)))
        conn.commit()
        conn.execute("VACUUM")
    finally:
        conn.close()


def make(out, now, days, ahead, seed_number):
    now = now.replace(second=0, microsecond=0)
    end = plant.midnight(now) + timedelta(days=ahead + 1, hours=6)
    history, staff, maintenance = seed.imagine(now, days, seed_number, ahead=ahead + 8)
    rnd = random.Random(seed_number + 404)
    with tempfile.TemporaryDirectory() as folder:
        production, application = (os.path.join(folder, n) for n in (plant.PRODUCTION_FILE, plant.APPLICATION_FILE))
        timeline = os.path.join(folder, "demo-timeline.db")
        seed_production.write(history, production)
        seed_application.write(application, history, staff, maintenance, seed_number)
        steps = Steps()
        slots = plan(steps, maintenance, history, now, end, rnd)
        script = scenes(now, end, slots)
        rows, lots, causes, silent, kg = play_production(production, application, now, end, script, rnd)
        give_causes(steps, causes, silent, script, rnd)
        waste(steps, kg, now, end, rnd)
        pointage(steps, staff, now, end, rnd)
        write_timeline(timeline, now, end, rows, lots, steps)
        stamp = f"{now:%Y%m%d-%H%M}-{uuid.uuid4().hex[:8]}"
        with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED, compresslevel=6) as archive:
            for path in (production, application, timeline):
                archive.write(path, os.path.basename(path))
            archive.writestr("stamp.txt", stamp)
    print(f"{out}: {stamp}, {os.path.getsize(out) / 1e6:.1f} MB\n  {len(history.snapshots)} snapshots up to {fmt(now)},"
          f" then {len(rows)} snapshots, {len(lots)} lots and {len(steps.rows)} statements up to {fmt(end)}")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--out", required=True, metavar="FILE", help="archive to write")
    ap.add_argument("--now", default=None, metavar="TIME", help='local time of the plant, "yyyy-MM-dd HH:mm" (default: this PC\'s)')
    ap.add_argument("--days", type=int, default=45, help="days of history, 20 to 120 (default 45)")
    ap.add_argument("--ahead", type=int, default=21, help="days to come, 1 to 60 (default 21)")
    ap.add_argument("--seed", type=int, default=7, help="random seed")
    args = ap.parse_args()
    if not 20 <= args.days <= 120 or not 1 <= args.ahead <= 60:
        ap.error("--days: 20 to 120, --ahead: 1 to 60")
    make(args.out, datetime.strptime(args.now, "%Y-%m-%d %H:%M") if args.now else datetime.now(), args.days, args.ahead, args.seed)


if __name__ == "__main__":
    main()
