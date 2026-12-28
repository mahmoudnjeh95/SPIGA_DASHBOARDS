"""
The demo production database (SQLite): what the check-weighers and the
Ricciarelli collector write, up to this minute. Used by seed.py; on its own it
only rebuilds that file, without the accounts, the staff or the planning:

    python database/seed_production.py [--days 28] [--out FILE]

The history is worked out from the production orders, so that what ran is what
was ordered: one run per order, the change of format at its end. 5-minute
snapshots, then one a minute over the last 26 h. Then "now" is staged so that
each screen has something to show:

  PL02  down on a mechanical panne, its return announced;
  PC03  stopped 7 minutes ago, no cause yet (the pop-up);
  CC04  in a planned cleaning slot;
  RIC2  silent for 25 minutes (disconnected);
  RIC1  receives a target of 230 g, not in Paramètres, chosen as 250 g;
  CC04  ran two days ago with a target of 1000 g and packs of 800 g;
  CC01, PL03  stopped earlier today, left to qualify.
"""
import argparse
import os
import random
import sqlite3
from collections import defaultdict
from datetime import datetime, timedelta

import plant
from plant import LINES, fmt

FINE_HOURS = 26                 # one snapshot a minute over the last hours
CHANGEOVER = timedelta(minutes=30)

DDL = """
CREATE TABLE Machines (
    MachineId   TEXT PRIMARY KEY,
    MachineName TEXT NOT NULL,
    MachineType TEXT NOT NULL,
    Sector      TEXT NOT NULL,
    IPAddress   TEXT NOT NULL,
    IsActive    INTEGER NOT NULL DEFAULT 1
);

CREATE TABLE Products (
    ProductId            INTEGER PRIMARY KEY AUTOINCREMENT,
    Code                 TEXT NOT NULL UNIQUE,
    ProductName          TEXT NOT NULL,
    TargetWeightGrams    REAL NOT NULL DEFAULT 0,
    PackagingSize        TEXT NOT NULL DEFAULT '',
    NominalRatePerMinute REAL NOT NULL DEFAULT 0
);

CREATE TABLE Employees (
    EmployeeId INTEGER PRIMARY KEY AUTOINCREMENT,
    Code       TEXT NOT NULL UNIQUE,
    FullName   TEXT NOT NULL,
    Role       TEXT NOT NULL DEFAULT 'Operateur'
);

CREATE TABLE Shifts (
    ShiftId   INTEGER PRIMARY KEY,
    ShiftName TEXT NOT NULL,
    StartHour INTEGER NOT NULL,
    EndHour   INTEGER NOT NULL
);

CREATE TABLE MachineStatusLog (
    LogId       INTEGER PRIMARY KEY AUTOINCREMENT,
    MachineId   TEXT NOT NULL,
    Timestamp   TEXT NOT NULL,
    IsConnected INTEGER NOT NULL,
    BeltRunning INTEGER NOT NULL,
    AlarmActive INTEGER NOT NULL
);

CREATE TABLE Notes (
    NoteId              INTEGER PRIMARY KEY AUTOINCREMENT,
    Content             TEXT NOT NULL,
    CreatedByEmployeeId INTEGER NOT NULL,
    CreatedAt           TEXT NOT NULL,
    IsActive            INTEGER NOT NULL DEFAULT 1
);

-- Same columns as stats.dbo.produzione (timestamps as 'yyyy-MM-dd HH:mm:ss').
CREATE TABLE produzione (
    progressivo              INTEGER PRIMARY KEY,
    ID_produzione            TEXT,
    numero_linea             TEXT,
    tempo_inizio             TEXT,
    tempo_fine               TEXT,
    terminata                INTEGER,
    codice_articolo          TEXT,
    operatore                TEXT,
    turno                    INTEGER,
    linea_produzione         TEXT,
    peso_netto_impostato     INTEGER,
    peso_max_registrato      REAL,
    peso_min_registrato      REAL,
    totale_confezioni        INTEGER,
    confezioni_sotto_toll    INTEGER,
    confezioni_ok            INTEGER,
    confezioni_sopra_toll    INTEGER,
    confezioni_indeterminate INTEGER,
    media_totale             REAL,
    deviazione_std           REAL,
    espulsi_metal            INTEGER
);

-- Same index as stiavelli_compat.sql: the app reads one line's time range at a time.
CREATE INDEX IX_produzione_linea_fine ON produzione(numero_linea, tempo_fine);
"""

# Only in the generated databases, not in one built from a real export.
DEMO_DDL = """
CREATE TABLE lotto (
    ID_produzione   TEXT,
    ora_fine        TEXT,
    dimensione      INTEGER,
    media_effettiva REAL
);
CREATE INDEX IX_lotto_ora_fine ON lotto(ora_fine);
-- What live_seed.py carries on (not read by the application). Also what tells
-- seed.py that this file is a demo one, which it may replace.
CREATE TABLE DemoLiveState (
    MachineId TEXT PRIMARY KEY, StoppedUntil TEXT NULL);
"""

SNAPSHOT_SQL = (
    "INSERT INTO produzione (ID_produzione, numero_linea, tempo_inizio, tempo_fine, terminata, codice_articolo,"
    " operatore, turno, linea_produzione, peso_netto_impostato, peso_max_registrato, peso_min_registrato,"
    " totale_confezioni, confezioni_sotto_toll, confezioni_ok, confezioni_sopra_toll, confezioni_indeterminate,"
    " media_totale, deviazione_std, espulsi_metal) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)"
)


class Order:
    """A production order and, once started, the run that made it."""

    def __init__(self, line, article, start, end):
        self.line, self.article = line, article
        self.start, self.end = start, end
        self.bags = 0                      # made so far
        self.quantity = 0
        self.status, self.comment, self.number = 0, None, ""
        self.has_order = True              # False: the line ran without one

    @property
    def weight(self):
        return self.article[2]


class Stop:
    def __init__(self, line, start, end, cause, component=None, technician=None, comment=None, expected=None):
        self.line, self.start, self.end, self.cause = line, start, end, cause
        self.component, self.technician, self.comment = component, technician, comment
        self.expected = expected


class Counters:
    """The cumulative counters of one production."""

    def __init__(self, tot=0, under=0, ok=0, over=0, indet=0, metal=0, weight_sum=0.0, low=None, high=None):
        self.tot, self.under, self.ok, self.over, self.indet, self.metal = tot, under, ok, over, indet, metal
        self.weight_sum, self.low, self.high = weight_sum, low, high

    def add(self, rnd, bags, average, target):
        under = min(bags, some_of(rnd, bags * rnd.uniform(0.002, 0.008)))
        over = min(bags - under, some_of(rnd, bags * rnd.uniform(0.002, 0.007)))
        indet = min(bags - under - over, some_of(rnd, bags * rnd.uniform(0, 0.0008)))
        self.under += under
        self.over += over
        self.indet += indet
        self.ok += bags - under - over - indet
        self.tot += bags
        self.metal += 1 if rnd.random() < 0.004 else 0
        self.weight_sum += average * bags
        self.low = min(self.low or target, target * rnd.uniform(0.968, 0.985))
        self.high = max(self.high or target, target * rnd.uniform(1.02, 1.038))

    @property
    def average(self):
        return round(self.weight_sum / self.tot, 1) if self.tot else 0


def some_of(rnd, share):
    """A whole number of bags averaging `share` (0.4 bag = 1 bag 4 times out of
    10): rounding down gave no rejected bag at all on 1-minute snapshots."""
    return int(share + rnd.random())


def day_factor(line, t):
    """Good and bad days: the same for a line and a day, whoever asks."""
    return random.Random(f"{line}{plant.shift_date(t):%Y%m%d}").uniform(0.86, 1.05)


def bags_made(rnd, line, weight, t, minutes):
    rate = LINES[line]["rates"][weight][0]
    return some_of(rnd, rate * LINES[line]["speed"] * day_factor(line, t) * rnd.uniform(0.93, 1.05) * minutes)


def pack_average(rnd, line, weight):
    return weight + LINES[line]["rates"][weight][1] + LINES[line]["bias"] + rnd.gauss(0, 0.5)


def production_id(line, code, start):
    return f"{line}{plant.article_code(code)}{start:%d.%m.%Y-%H:%M:%S}"


def snapshot(line, code, target, start, t, counters, sigma, ended=False, average=None):
    c = counters
    return (production_id(line, code, start), line, fmt(start), fmt(t), 1 if ended else 0, plant.article_code(code),
            "", 0, line, target, round(c.high or target, 1), round(c.low or target, 1), c.tot, c.under, c.ok, c.over,
            c.indet, c.average if average is None else average, sigma, c.metal)


class History:
    """Everything the production leaves for the application database."""

    def __init__(self, now, start):
        self.now, self.start = now, start
        self.orders, self.stops = [], []
        self.snapshots, self.lots, self.live = [], [], []
        self.poste_kg = defaultdict(float)    # (line, day, shift) -> kg packed


def make_orders(rnd, start, now, ahead=5):
    """Orders back to back on each line, from the first day to `ahead` days ahead."""
    orders = []
    horizon = plant.midnight(now) + timedelta(days=ahead)
    for line, cfg in LINES.items():
        articles, index = cfg["articles"], rnd.randint(0, len(cfg["articles"]) - 1)
        t = start + timedelta(hours=rnd.choice([0, 1, 2, 3]))
        while t < horizon:
            end = t + timedelta(hours=rnd.choice([24, 32, 40, 48, 56]))
            # Nothing changes over in the last hours nor in the next ones:
            # the stops staged below keep their line's current run.
            if abs(end - now) < timedelta(hours=9):
                end = now + timedelta(hours=9 + rnd.randint(0, 8))
                end = end.replace(minute=0, second=0, microsecond=0)
            orders.append(Order(line, articles[index % len(articles)], t, end))
            index += 1
            t = end + (timedelta(hours=rnd.choice([0, 0, 2])) if end > now else timedelta())
    return orders


def staged_stops(now):
    """Today's script: line -> stops ("SLOT" = covered by a planned slot)."""
    def ago(minutes):
        return now - timedelta(minutes=minutes)

    return [
        Stop("PL02", ago(38), None, "MECA", "Mâchoires de soudure", plant.TECHNICIANS[0],
             "Résistance de soudure HS, remplacement en cours", now + timedelta(minutes=25)),
        Stop("PC03", ago(7), None, None),
        Stop("CC04", ago(52), None, "SLOT"),
        Stop("RIC2", ago(25), None, None),
        Stop("CC01", ago(190), ago(176), None),
        Stop("PL03", ago(240), ago(219), None),
    ]


def silences(now):
    """line -> (from, to) without any snapshot."""
    old = plant.midnight(now) - timedelta(days=10) + timedelta(hours=9)
    return {"RIC2": (now - timedelta(minutes=25), now), "RIC1": (old, old + timedelta(hours=3))}


def staged_targets(now):
    """Targets received that are not the ones of the packs:
    (line, from, to, received g)."""
    day = plant.midnight(now)
    return [
        ("PC01", day - timedelta(days=6, hours=-9), day - timedelta(days=6, hours=-13), 250),
        ("PC02", day - timedelta(days=4, hours=-15), day - timedelta(days=4, hours=-20), 450),
        ("RIC1", day - timedelta(days=1, hours=-10), now + timedelta(days=1), 230),
        ("CC04", day - timedelta(days=2, hours=-7), day - timedelta(days=2, hours=-19), 1000),
    ]


def build(now, days, seed, fixed_stops=(), ahead=5):
    """The history of the last `days` days. fixed_stops: stops decided
    elsewhere (preventive maintenance, conducteur absent and not replaced).
    ahead: days of orders already planned."""
    rnd = random.Random(seed)
    now = now.replace(second=0, microsecond=0)
    start = plant.midnight(now) - timedelta(days=days)
    history = History(now, start)
    history.orders = make_orders(rnd, start, now, ahead)
    fine_from = now - timedelta(hours=FINE_HOURS)
    fine_from -= timedelta(minutes=fine_from.minute % 5)
    quiet, targets = silences(now), staged_targets(now)

    for line, cfg in LINES.items():
        orders = [o for o in history.orders if o.line == line]
        # CC04's staged target needs packs of 800 g at that time: on one order
        # only, the one that covers most of it, and the target is received
        # only during that order, so that a single run is off target whatever
        # the date the demo is made.
        for i, (received_line, a, b, received) in enumerate(targets):
            if received_line == line == "CC04":
                overlap = [(min(o.end, b) - max(o.start, a), o) for o in orders if o.start < b and a < o.end]
                if overlap:
                    o = max(overlap, key=lambda p: p[0])[1]
                    o.article = cfg["articles"][2]
                    targets[i] = (received_line, max(a, o.start), min(b, o.end), received)
        # RIC1: one run whose weight was never recorded.
        unweighed = orders[1] if line == "RIC1" else None
        stops = plan_stops(rnd, history, line, orders, fixed_stops, fine_from)
        run_line(rnd, history, line, orders, stops, fine_from, quiet.get(line), unweighed,
                 [t for t in targets if t[0] == line])
        history.stops += stops
    finish_orders(rnd, history)
    history.snapshots.sort(key=lambda r: (r[3], r[1]))
    return history


def plan_stops(rnd, history, line, orders, fixed_stops, fine_from):
    """The stops of a line, one cause at a time: the script, those decided
    elsewhere, the changes of format, then random ones in the time left."""
    now = history.now
    taken = [s for s in staged_stops(now) if s.line == line]

    def free(start, end, margin=12):
        gap = timedelta(minutes=margin)
        return all((s.end or now) + gap <= start or end + gap <= s.start for s in taken)

    for order, following in zip(orders, orders[1:]):
        if order.end < now:
            same = order.article == following.article
            taken.append(Stop(line, order.end - CHANGEOVER, order.end, "NETT" if same else "FORMAT",
                              comment="Nettoyage fin de lot" if same else "Changement d'article"))
    silence = silences(now).get(line)
    if silence and silence[1] < now:
        taken = [s for s in taken if (s.end or now) <= silence[0] or silence[1] <= s.start]
        taken.append(Stop(line, *silence, "SILENCE"))
    for s in fixed_stops:
        if s.line == line and s.end < now and s.start > history.start + timedelta(hours=6) and free(s.start, s.end):
            taken.append(s)

    quiet_from = min([s.start for s in taken if s.end is None] + [now]) - timedelta(minutes=25)
    t = history.start + timedelta(minutes=rnd.randint(200, 400))
    while t < quiet_from:
        fine = t >= fine_from
        step = 1 if fine else 5
        # On the snapshots' minutes exactly: seconds left here made the first
        # interval of the stop count as production.
        a = t.replace(second=0, microsecond=0) - timedelta(minutes=t.minute % step)
        micro = rnd.random() < 0.45           # under the 5 min threshold
        cause, minutes = ("MICRO", rnd.randint(1, 3)) if micro else plant.pick_cause(rnd)
        if not fine:
            minutes = max(5, round(minutes / 5) * 5)
        b = a + timedelta(minutes=minutes)
        # A micro-stop does not show between two 5-minute snapshots.
        if b < quiet_from and (fine or not micro) and free(a, b):
            details = (None, None, None) if micro else plant.cause_details(rnd, cause)
            taken.append(Stop(line, a, b, cause, *details))
        t = b + timedelta(minutes=rnd.expovariate(LINES[line]["stops"] / 60) + 12)
    # A few old ones nobody ever qualified.
    for s in taken:
        if s.end and now - s.end > timedelta(hours=30) and s.cause not in ("SILENCE", "PREV", "MICRO") and rnd.random() < 0.04:
            s.cause = None
    return sorted(taken, key=lambda s: s.start)


def run_line(rnd, history, line, orders, stops, fine_from, silence, unweighed, targets):
    now, position = history.now, 0
    for order in orders:
        if order.start >= now:
            break
        code, _, weight = order.article
        rate = LINES[line]["rates"][weight][0]
        counters, sigma = Counters(), round(rnd.uniform(1.6, 3.2), 2)
        lot_bags, lot_sum, received = 0, 0.0, weight
        t = order.start
        while t < min(order.end, now):
            before = t
            t += timedelta(minutes=1 if t >= fine_from else 5)
            while position < len(stops) and (stops[position].end or now) <= before:
                position += 1
            stopped = position < len(stops) and stops[position].start <= before
            minutes = (t - before).total_seconds() / 60
            bags = 0 if stopped else bags_made(rnd, line, weight, before, minutes)
            target = next((g for _, a, b, g in targets if a <= before < b), weight)
            closing = lot_bags >= rate * 10 or stopped or target != received or t >= order.end
            if lot_bags and closing:
                history.lots.append((production_id(line, code, order.start), fmt(before), lot_bags,
                                     round(lot_sum / lot_bags, 2)))
                lot_bags, lot_sum = 0, 0.0
            received = target
            if bags:
                average = pack_average(rnd, line, weight)
                counters.add(rnd, bags, average, weight)
                history.poste_kg[line, plant.shift_date(before), plant.shift_of(before)] += bags * weight / 1000
                if line not in plant.NO_LOTS:
                    lot_bags += bags
                    lot_sum += average * bags
            if silence and silence[0] < t < silence[1] or silence and t == now == silence[1]:
                continue                      # nothing reaches the database
            history.snapshots.append(snapshot(line, code, target, order.start, t, counters, sigma,
                                              ended=t >= order.end, average=0 if order is unweighed else None))
        if lot_bags:
            history.lots.append((production_id(line, code, order.start), fmt(t), lot_bags, round(lot_sum / lot_bags, 2)))
        order.bags = counters.tot
    until = {"PC03": now + timedelta(minutes=3), "PL02": now + timedelta(minutes=25),
             "CC04": now + timedelta(minutes=68), "RIC2": now + timedelta(minutes=3)}.get(line)
    history.live.append((line, fmt(until) if until else None))


def finish_orders(rnd, history):
    """Quantities, numbers and the odd cases of the orders."""
    now = history.now
    for o in history.orders:
        rate, speed = LINES[o.line]["rates"][o.weight][0], LINES[o.line]["speed"]
        hours = (o.end - o.start).total_seconds() / 3600
        if o.end <= now:
            o.quantity, o.status = round(o.bags * rnd.uniform(0.96, 1.03), -3), 1
        elif o.start < now:
            done = (now - o.start) / (o.end - o.start)
            # PL01 cannot hold its date: the late order of the board.
            o.quantity = round(o.bags / max(done, 0.05) * (1.45 if o.line == "PL01" else 0.98), -3)
        else:
            o.quantity = round(rate * 60 * hours * speed * 0.9, -3)
        o.quantity = max(1000, int(o.quantity))
        # PL03 runs without an order.
        o.has_order = not (o.line == "PL03" and o.start < now < o.end)
    ahead = sorted((o for o in history.orders if o.start > now), key=lambda o: o.start)
    if len(ahead) > 3:
        ahead[0].comment = "URGENT : commande export, à livrer en priorité"
        ahead[2].status, ahead[2].comment = 2, "Annulée par le client"
        ahead[3].comment = "Attendre la livraison du film avant de lancer"
    counts = defaultdict(int)
    for o in sorted((o for o in history.orders if o.has_order), key=lambda o: (o.start, o.line)):
        counts[o.start.year] += 1
        o.number = f"OF-{o.start.year}-{counts[o.start.year]:04}"


def write(history, path):
    """A new database file at `path` (which must not exist)."""
    conn = sqlite3.connect(path)
    try:
        conn.executescript(DDL + DEMO_DDL)
        conn.executemany("INSERT INTO Machines VALUES (?,?,?,?,?,1)", plant.MACHINES)
        conn.executemany("INSERT INTO Shifts VALUES (?,?,?,?)", plant.SHIFTS)
        conn.executemany("INSERT INTO Employees (Code, FullName, Role) VALUES (?,?,'Chef d''equipe')",
                         [(f"CE0{i + 1}", f"Chef d'équipe {t}") for i, t in enumerate("ABCD")])
        products = {plant.article_code(c): (name, weight) for cfg in LINES.values()
                    for c, name, weight in reversed(cfg["articles"])}
        conn.executemany("INSERT INTO Products (Code, ProductName, TargetWeightGrams) VALUES (?,?,?)",
                         [(code, *p) for code, p in products.items()])
        conn.executemany(SNAPSHOT_SQL, history.snapshots)
        conn.executemany("INSERT INTO lotto VALUES (?,?,?,?)", history.lots)
        conn.executemany("INSERT INTO DemoLiveState VALUES (?,?)", history.live)
        conn.commit()
        conn.execute("VACUUM")
    finally:
        conn.close()


def is_demo(path):
    """Whether this SQLite file was made here (and may be replaced)."""
    conn = sqlite3.connect(path)
    try:
        return conn.execute("SELECT COUNT(*) FROM sqlite_master WHERE name = 'DemoLiveState'").fetchone()[0] > 0
    except sqlite3.DatabaseError:
        return False
    finally:
        conn.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--out", default=os.path.join(plant.HERE, plant.PRODUCTION_FILE), help="database file to write")
    parser.add_argument("--days", type=int, default=28, help="days of history (default 28)")
    parser.add_argument("--seed", type=int, default=7, help="random seed")
    args = parser.parse_args()
    if os.path.exists(args.out) and not is_demo(args.out):
        raise SystemExit(f"{args.out} n'est pas une base de démonstration : supprimez-la vous-même pour la remplacer.")
    history = build(datetime.now(), args.days, args.seed)
    temporary = args.out + ".new"
    if os.path.exists(temporary):
        os.remove(temporary)
    write(history, temporary)
    os.replace(temporary, args.out)
    print(f"{args.out}: {len(history.snapshots)} snapshots, {len(history.lots)} lots, "
          f"{fmt(history.start)} -> {fmt(history.now)}")


if __name__ == "__main__":
    main()
