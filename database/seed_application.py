"""
The demo application database (SQLite): accounts and roles, platforms, staff
and pointage, planning, causes of the stops, waste, settings, note, audit.
Used by seed.py, which gives it the production of seed_production.py.

The tables come from the application's own migration files, and the roles from
its own templates (RoleTemplates.cs), read here: the application starts on this
file as on one it made, and applies its later migrations to it.
"""
import base64
import glob
import hashlib
import json
import os
import random
import re
import sqlite3
from collections import defaultdict
from datetime import datetime, timedelta

import plant
from plant import LINES, fmt
from seed_production import Stop
from seed_staff import MONTHLY_LIMIT_HOURS, chef_login

SRC = os.path.join(plant.HERE, "..", "src")
MIGRATIONS = os.path.join(SRC, "Spiga.Data", "Migrations", "Sqlite")

# Development only, the same for every demo account (README).
PASSWORD = "Admin2026secure"
WORKSTATION = "PC-DEMO"
FOREVER = "9999-12-31 00:00:00"            # DataScope.Forever: locked until unlocked


# ---------- read from the application's sources ----------

def source(*path):
    with open(os.path.join(SRC, *path), encoding="utf-8-sig") as f:
        return f.read()


def migrations():
    """[(version, sql)] in order, as Migrator.cs runs them."""
    files = [(int(os.path.basename(p).split("_")[0]), p) for p in glob.glob(os.path.join(MIGRATIONS, "[0-9]*.sql"))]
    if not files:
        raise SystemExit(f"Aucune migration trouvée dans {os.path.abspath(MIGRATIONS)}.")
    out = []
    for version, path in sorted(files):
        with open(path, encoding="utf-8-sig") as f:
            out.append((version, f.read()))
    return out


def role_templates(demo=False):
    """[(code, name, description, permissions, assignable codes)] of
    RoleTemplates.cs; demo: with those of its Demo list, whose entries of a
    code already there only add rights to it. Stops on anything it does not
    know, rather than giving a role fewer rights than the application would."""
    constant = r'public const string (\w+) = "([^"]+)"'
    modules = dict(re.findall(constant, source("Spiga.Core", "Security", "ModuleCatalog.cs").split("class ModuleCatalog")[0]))
    perms = dict(re.findall(constant, source("Spiga.Core", "Security", "PermissionCatalog.cs")))
    if demo:
        roles = {r[0]: r for r in role_templates()}
        for code, name, description, keys, assignable in read_templates(2, modules, perms):
            if code in roles:
                was = roles[code]
                roles[code] = (*was[:3], sorted({*was[3], *keys}), was[4])
            else:
                roles[code] = (code, name, description, keys, assignable)
        return list(roles.values())
    return read_templates(1, modules, perms)


def read_templates(which, modules, perms):
    text = source("Spiga.Core", "Security", "RoleTemplates.cs").split("WithOpening(new Template[]")[which].split("\n    });")[0]
    text = re.sub(r"^\s*//.*$", "", text, flags=re.M)
    roles = []
    for part in re.split(r'\n\s*new\((?=")', text)[1:]:
        code, name, description, body = re.match(r'"([^"]+)", "([^"]*)", "([^"]*)",(.*)', part, re.S).groups()
        last = re.search(r"(?:Array\.Empty<string>\(\)|new\[\] \{([^{}]*)\})\s*\),?\s*$", body)
        assignable = re.findall(r'"([^"]+)"', last.group(1) or "")
        body, keys = body[:last.start()], []

        def take(pattern, make):
            nonlocal body
            for found in re.findall(pattern, body):
                keys.extend(make(found))
            body = re.sub(pattern, "", body)

        names = lambda text: [modules[m] for m in re.findall(r"Modules\.(\w+)", text)]
        take(r"Views\(([^()]*)\)", lambda t: [m + ":voir" for m in names(t)])
        take(r"Exports\(([^()]*)\)", lambda t: [m + ":exporter" for m in names(t)])
        take(r"Perm\.View\((Modules\.\w+)\)", lambda t: [m + ":voir" for m in names(t)])
        take(r"Perm\.(\w+)", lambda t: [perms[t]])
        take(r'"([^"]+)"', lambda t: [t])
        rest = re.sub(r"\b(new|Concat|Append|ToArray)\b|[\s.,(){}\[\]]", "", body)
        if rest:
            raise SystemExit(f"RoleTemplates.cs : « {rest} » non reconnu dans le rôle {code} ; adaptez database/seed_application.py.")
        # WithOpening: every role but the screens opens the application.
        if not code.startswith("ecran-"):
            keys.append(perms["OuvrirApplication"])
            if perms["TableauDetaille"] in keys:
                keys.append(perms["OuvrirDashboard"])
        # PermissionSet: any right on a module shows the module.
        keys += [k.split(":")[0] + ":voir" for k in keys]
        roles.append((code, name, description, sorted(set(keys)), assignable))
    if not roles:
        raise SystemExit("Aucun modèle de rôle lu dans RoleTemplates.cs.")
    return roles


def waste_reasons():
    found = re.findall(r'\(WasteKind\.(\w+), "([^"]+)"\)', source("Spiga.Data", "Migrator.cs"))
    if not found:
        raise SystemExit("Aucun motif de déchet lu dans Migrator.cs.")
    return found


def hash_password(password):
    """As PasswordHasher.cs: PBKDF2-SHA256, 210 000 iterations."""
    salt = os.urandom(16)
    key = hashlib.pbkdf2_hmac("sha256", password.encode(), salt, 210_000, 32)
    return f"pbkdf2-sha256$210000${base64.b64encode(salt).decode()}${base64.b64encode(key).decode()}"


# ---------- maintenance (before the production: it stops the lines) ----------

class Maintenance:
    """Preventive rules and the slots of the calendar."""

    TASKS = [("Graissage convoyeur", 0, 7, 0, 30), ("Contrôle mâchoires de soudure", 0, 14, 0, 45),
             ("Étalonnage peseuse", 0, 30, 0, 60), ("Remplacement téflon mâchoires", 1, 0, 1_500_000, 40)]

    def __init__(self, now, start, seed):
        self.rnd = rnd = random.Random(seed + 202)
        self.plans, self.events, self.stops = [], [], []
        today = plant.midnight(now)
        for i, line in enumerate(LINES):
            for j, (task, kind, days, bags, minutes) in enumerate(self.TASKS):
                if kind == 0 and days != 7 and (i + j) % 2:
                    continue
                if kind == 1:
                    # Worn from a third to nearly all, one of them past its limit.
                    share = 1.05 if line == "PC01" else 0.3 + (i * 0.17) % 0.62
                    rate = next(iter(LINES[line]["rates"].values()))[0] * LINES[line]["speed"] * 0.9 * 1440
                    first = last = today - timedelta(days=max(1, round(share * bags / rate)), hours=-9)
                    dates = [last]
                else:
                    # Monday first: a slot a day at most on a line.
                    age = 1 + (i * 3 + j * 5) % (days - 1)
                    if line == "PC03" and days == 7:
                        age = 9                     # overdue, not planned
                    last = today - timedelta(days=age, hours=-9)
                    dates = [last]
                    while dates[-1] - timedelta(days=days) > start + timedelta(days=1):
                        dates.append(dates[-1] - timedelta(days=days))
                plan = len(self.plans) + 1
                self.plans.append([line, task, kind, days, bags, minutes, last])
                for at in dates:
                    if at < start + timedelta(days=1):
                        continue
                    technician = rnd.choice(plant.TECHNICIANS)
                    stop = Stop(line, at, at + timedelta(minutes=minutes), "PREV", None, technician, task)
                    self.stops.append(stop)
                    self.events.append((plan, line, task, at, minutes, 1, stop.end, technician, None, 0, stop))
                due = last + timedelta(days=days)
                if kind == 0 and now < due < today + timedelta(days=7):
                    self.events.append((plan, line, task, due, minutes, 0, None, None, None, 0, None))
        hour = now.replace(minute=0, second=0, microsecond=0)
        self.events += [
            (None, "CC02", "Changement courroie doseur", hour + timedelta(hours=2), 60, 0, None, None, None, 0, None),
            (None, "PC01", "Contrôle détecteur de métaux", today + timedelta(days=1, hours=8), 45, 0, None, None, None, 0, None),
            (None, "CC04", "Nettoyage planifié", now - timedelta(minutes=52), 120, 0, None, None, None, 1, None),
            (None, "PL03", "Pas de commande", today + timedelta(days=2, hours=6), 480, 0, None, None, None, 1, None),
            # Its time is past and nobody closed it.
            (None, "PL01", "Remplacement cellule", now - timedelta(hours=11), 30, 0, None, plant.TECHNICIANS[1], None, 0, None),
            (None, "PC02", "Révision moteur", today + timedelta(days=1, hours=14), 90, 2, None, None, "Reportée : pièce non reçue", 0, None),
        ]

    def write(self, conn, history):
        # Only the maintenances that found their place in the production.
        kept = {id(s) for s in history.stops}
        for line, task, kind, days, bags, minutes, last in self.plans:
            conn.execute(
                "INSERT INTO PlanMaintenancePlans (MachineId, Task, Kind, IntervalDays, IntervalBags, DurationMinutes,"
                " LastDoneAt, IsActive) VALUES (?,?,?,?,?,?,?,1)", (line, task, kind, days, bags, minutes, fmt(last)))
        for plan, line, task, at, minutes, status, done, technician, comment, kind, stop in self.events:
            if stop is None or id(stop) in kept:
                conn.execute(
                    "INSERT INTO PlanMaintenanceEvents (PlanId, MachineId, Task, PlannedStart, DurationMinutes, Status, DoneAt,"
                    " Technician, Comment, Kind) VALUES (?,?,?,?,?,?,?,?,?,?)",
                    (plan, line, task, fmt(at), minutes, status, fmt(done) if done else None, technician, comment, kind))


# ---------- the database ----------

class Application:
    def __init__(self, conn, history, staff, maintenance, seed, demo=False):
        self.demo = demo                        # the demonstration site: the fabrication too
        self.conn, self.history, self.staff, self.maintenance = conn, history, staff, maintenance
        self.rnd = random.Random(seed + 303)
        self.now, self.start = history.now, history.start
        self.journal = []                       # (at, login, module, action, target, details, old, new)

    def write(self):
        self.schema()
        self.conn.execute("BEGIN")              # one transaction: all of it or nothing
        self.accounts()
        self.settings()
        self.staff.write(self.conn)
        self.maintenance.write(self.conn, self.history)
        self.orders()
        self.causes()
        self.targets()
        self.waste()
        self.audit()
        self.conn.commit()

    def log(self, at, login, module, action, target="", details="", old=None, new=None):
        if at <= self.now:
            self.journal.append((fmt(at), login, module, action, target, details, old, new))

    def schema(self):
        """As Migrator.cs does. AppliedAt = the first day of the demo: the
        check of the targets only looks at what came after its version."""
        self.conn.execute("CREATE TABLE IF NOT EXISTS SchemaVersion (Version INTEGER NOT NULL PRIMARY KEY, AppliedAt TEXT NOT NULL)")
        for version, sql in migrations():
            self.conn.executescript(sql)
            self.conn.execute("INSERT INTO SchemaVersion (Version, AppliedAt) VALUES (?,?)", (version, fmt(self.start)))
            self.conn.commit()

    # ---------- accounts ----------

    def accounts(self):
        conn, now, first = self.conn, self.now, self.start + timedelta(hours=8)
        roles = {}

        def role(code, name, description, system=0):
            roles[code] = conn.execute(
                "INSERT INTO Roles (Code, Name, Description, IsSystem, IsActive, CreatedAt, UpdatedAt) VALUES (?,?,?,?,1,?,?)",
                (code, name, description, system, fmt(first), fmt(first))).lastrowid

        role("admin", "Administrateur", "Tous les droits. Rôle système, non modifiable.", 1)
        templates = role_templates(self.demo)
        for code, name, description, permissions, _ in templates:
            role(code, name, description)
            conn.executemany("INSERT INTO RoleGrants (RoleId, Permission) VALUES (?,?)", [(roles[code], p) for p in permissions])
            self.log(first, "admin", "utilisateurs", "Rôle créé", name, "Modèle")
        for code, _, _, _, assignable in templates:
            conn.executemany("INSERT INTO RoleAssignables (RoleId, AssignableRoleId) VALUES (?,?)",
                             [(roles[code], roles[a]) for a in assignable])

        platforms = {}
        for name, description, active, machines in [
                ("Conditionnement couscous", "CC01 à CC04", 1, "CC01 CC02 CC03 CC04"),
                ("Pâte courte", "Peseuses", 1, "PC01 PC02 PC03"),
                ("Multi-secteurs", "À cheval sur deux secteurs", 1, "CC04 PC01"),
                ("Ancienne plateforme", "Plus utilisée", 0, "PL03"),
                ("Nouvelle plateforme", "Machines à choisir", 1, "")]:
            platforms[name] = conn.execute(
                "INSERT INTO Platforms (Name, Description, IsActive, CreatedAt, UpdatedAt) VALUES (?,?,?,?,?)",
                (name, description, active, fmt(first), fmt(first))).lastrowid
            conn.executemany("INSERT INTO PlatformMachines (PlatformId, MachineId, Sector) VALUES (?,?,?)",
                             [(platforms[name], m, plant.SECTOR_OF[m]) for m in machines.split()])
            self.log(first, "admin", "utilisateurs", "Plateforme créée", name, new=machines.replace(" ", ", "))

        d, b, c, a = plant.TEAMS
        couscous, multi = str(platforms["Conditionnement couscous"]), str(platforms["Multi-secteurs"])
        # login, name, [(role, team, platforms, valid from, valid to)], columns of Users
        users = [
            ("admin", "Administrateur", [("admin", "", "", None, None)], {}),
            ("direction", "Compte Direction", [("direction", "", "", None, None)], {}),
            ("prod", "Compte Resp. Production", [("resp-production", "", "", None, None)], {}),
            ("qualite", "Compte Resp. Qualité", [("resp-qualite", "", "", None, None)], {}),
            ("maint", "Compte Resp. Maintenance", [("resp-maintenance", "", "", None, None)], {}),
            ("rh", "Compte Resp. RH", [("resp-rh", "", "", None, None)], {}),
            ("ecrantv", "Écran TV hall", [("ecran-tv", "", "", None, None)], {}),
            ("ecrandash", "Écran tableau de bord", [("ecran-dashboard", "", "", None, None)], {}),
        ]
        for team in sorted(plant.TEAMS):
            letter = team[-1]
            users.append((f"chef.{letter.lower()}", f"Chef équipe {letter}", [("chef-equipe", team, "", None, None)], {}))
            users.append((f"oper.{letter.lower()}", f"Opérateur équipe {letter}", [("operateur", team, "", None, None)], {}))
        day = timedelta(days=1)
        users += [
            ("chef.multi", "Chef plateforme multi-secteurs", [("chef-equipe", c, multi, None, None)], {}),
            ("oper.couscous", "Opérateur couscous (plateforme)", [("operateur", c, couscous, None, None)], {}),
            ("double", "Qualité et maintenance (deux rôles)",
             [("resp-qualite", "", "", None, None), ("resp-maintenance", "", "", now - 7 * day, now + 21 * day)], {}),
            ("interim", "Intérimaire (droits expirés)", [("operateur", b, "", now - 60 * day, now - 5 * day)], {}),
            ("inactif", "Compte désactivé", [("operateur", a, "", None, None)], {"IsActive": 0}),
            ("nouveau", "Premier accès", [("operateur", d, "", None, None)], {"MustChangePassword": 1}),
            ("bloque", "Compte bloqué", [("operateur", b, "", None, None)], {"FailedAttempts": 5, "LockedUntil": FOREVER}),
        ]
        if self.demo:
            users.append(("resp.fab", "Responsable Fabrication", [("resp-fabrication", "", "", None, None)], {}))
            users.append(("resp.cond", "Responsable Conditionnement", [("resp-conditionnement", "", "", None, None)], {}))
            for n in "ABCD":                    # FabTeams.All (FabricationPeople.cs)
                users.append((f"fab.{n.lower()}", f"Chef de fabrication {n}", [("chef-fabrication", f"Equipe {n}", "", None, None)], {}))
                users.append((f"ligne.{n.lower()}", f"Chef de ligne {n}", [("conducteur-fabrication", f"Equipe {n}", "", None, None)], {}))
        for i, (login, name, given, columns) in enumerate(users):
            at = first + timedelta(minutes=5 * i)
            signed = None if login in ("nouveau", "inactif") else now - timedelta(hours=1 + i * 1.7)
            row = dict(Login=login, DisplayName=name, PasswordHash=hash_password(PASSWORD), MustChangePassword=0, IsActive=1,
                       LastLoginAt=fmt(signed) if signed else None, PasswordChangedAt=fmt(at), CreatedAt=fmt(at), UpdatedAt=fmt(at))
            row.update(columns)
            user = conn.execute(f"INSERT INTO Users ({','.join(row)}) VALUES ({','.join('?' * len(row))})", tuple(row.values())).lastrowid
            for code, team, on, since, until in given:
                conn.execute(
                    "INSERT INTO UserRoles (UserId, RoleId, ScopeTeam, ScopePlatforms, ValidFrom, ValidTo) VALUES (?,?,?,?,?,?)",
                    (user, roles[code], team, on, *(fmt(plant.midnight(t)) if t else None for t in (since, until))))
            if login == "admin":
                self.log(at, login, "utilisateurs", "Installation : premier administrateur", login)
            else:
                self.log(at, "admin", "utilisateurs", "Utilisateur créé", login, new=f"{name} · {', '.join(g[0] for g in given)}")
            for back in range(0, 6):
                if signed:
                    self.log(signed - timedelta(days=back * 2), login, "utilisateurs", "Connexion", login)
        for minutes in range(5):
            self.log(now - timedelta(hours=20, minutes=-minutes), "bloque", "utilisateurs", "Échec de connexion", "bloque", "Mot de passe incorrect")
        self.log(now - timedelta(hours=20, minutes=-5), "bloque", "utilisateurs", "Compte bloqué", "bloque", "5 échecs")
        self.log(now - 5 * day, "admin", "utilisateurs", "Mot de passe réinitialisé", "nouveau")

    # ---------- settings ----------

    def settings(self):
        conn, now = self.conn, self.now
        first = self.start + timedelta(hours=9)

        def setting(key, value, by="admin", at=first):
            conn.execute("INSERT INTO AppSettings (Key, Value, UpdatedAt, UpdatedBy) VALUES (?,?,?,?)", (key, json.dumps(value), fmt(at), by))

        # PlantDataMode.Application: the planning and the shared settings are
        # in this database, as on every site that never ran version 2.0.
        setting("plant-data.location", {"Mode": 2, "ChangedAt": first.isoformat(), "ChangedBy": WORKSTATION})
        setting("pointage.heures-sup", {"MonthlyLimitHours": MONTHLY_LIMIT_HOURS}, "prod")
        self.log(first, "prod", "pointage", "Limite d'heures sup. modifiée", "Limite mensuelle", old="aucune", new=f"{MONTHLY_LIMIT_HOURS} h")
        # A station takes the shared settings when their version is not the
        # one it has: a number from the clock is new after each seed.
        conn.execute("INSERT INTO AppSharedSettings (Id, Version, Json, UpdatedAt, UpdatedBy) VALUES (1,?,?,?,?)",
                     (int(datetime.now().timestamp()) // 60, json.dumps(self.shared_settings(), ensure_ascii=False), fmt(first), WORKSTATION))
        note = (f"Objectif du jour : {self.daily_target()} t conditionnées  ·  Audit qualité à 10 h  ·  "
                f"Casque et charlotte obligatoires dans l'atelier")
        at = now - timedelta(hours=3)
        conn.execute("INSERT INTO Notes (Content, CreatedBy, CreatedByName, Workstation, CreatedAt, IsActive) VALUES (?,?,?,?,?,1)",
                     (note, "prod", "Compte Resp. Production", WORKSTATION, fmt(at)))
        self.log(at, "prod", "conditionnement", "Note du tableau de bord modifiée", "Note", new=note)

    def shared_settings(self):
        """SharedSettings.cs, with the rates the production was made with."""
        return {
            "NominalRates": [{"MachineId": line, "WeightGrams": weight, "RatePerMinute": rate, "TareGrams": tare}
                             for line, cfg in LINES.items() for weight, (rate, tare) in sorted(cfg["rates"].items())],
            "MachineTrsTargets": {line: plant.TRS_TARGET for line in LINES},
            "MachineTrsTolerances": {},
            "MachineWeightBands": {},
            "PlannedBreaks": [{"Start": f"{m // 60:02}:{m % 60:02}:00", "DurationMinutes": plant.BREAK_MINUTES} for m in plant.BREAKS],
            "StopThresholdMinutes": plant.STOP_THRESHOLD,
            "TeamRotation": {
                "TeamNames": plant.TEAMS,
                "RotationStartDate": plant.ROTATION_START.isoformat(),
                "Pattern": [{"CycleDay": day, "ShiftId": shift + 1, "TeamIndex": team}
                            for day, teams in enumerate(plant.CYCLE) for shift, team in enumerate(teams)],
            },
            "DataStartDate": self.start.isoformat(),
            "DashboardLines": [{"Name": n, "Sector": s, "MachineIds": m, "PlannedMachines": p} for n, s, m, p in plant.DASHBOARD_LINES],
            "ShowWebStopAlerts": True,
        }

    def daily_target(self):
        """What the last full days made, a little more, in tens of tonnes."""
        days = defaultdict(float)
        for (_, day, _), kg in self.history.poste_kg.items():
            days[day] += kg / 1000
        full = [days[plant.shift_date(self.now) - timedelta(days=i)] for i in range(1, 8)]
        return int(round(sum(full) / len(full) * 1.03, -1))

    # ---------- planning ----------

    def orders(self):
        for o in self.history.orders:
            if not o.has_order:
                continue
            row = self.conn.execute(
                "INSERT INTO PlanProductionOrders (OrderNo, MachineId, Product, TargetWeightGrams, QuantityBags, PlannedStart,"
                " PlannedEnd, Status, Comment) VALUES (?,?,?,?,?,?,?,?,?)",
                (o.number, o.line, o.article[1], o.weight, o.quantity, fmt(o.start), fmt(o.end), o.status, o.comment)).lastrowid
            text = f"Machine : {o.line} · N° : {o.number} · Produit : {o.article[1]} · Sacs : {o.quantity}"
            if o.end > self.now - timedelta(days=5):
                self.log(min(o.start, self.now) - timedelta(hours=20), "prod", "maintenance", "Ordre de fabrication : création", f"Ordre de fabrication n°{row}", new=text)
            if o.status == 2:
                self.log(self.now - timedelta(hours=5), "prod", "maintenance", "Ordre de fabrication : annulation", f"Ordre de fabrication n°{row}",
                         old=text + " · Statut : planifié", new=text + " · Statut : annulé")

    def causes(self):
        """One row per team, as the qualification page saves them."""
        rnd, now = self.rnd, self.now
        for s in self.history.stops:
            end = s.end or now
            if s.cause in (None, "MICRO", "SLOT", "SILENCE") or plant.net_minutes(s.start, end) < plant.STOP_THRESHOLD:
                continue
            for a, b in plant.poste_pieces(s.start, end):
                at = min(now, b + timedelta(minutes=rnd.randint(2, 40)))
                row = self.conn.execute(
                    "INSERT INTO PlanStopQualifications (MachineId, StopStart, StopEnd, ShiftDate, ShiftId, Team, CauseCode,"
                    " Component, Technician, Comment, IsManual, CreatedAt, ExpectedEnd) VALUES (?,?,?,?,?,?,?,?,?,?,0,?,?)",
                    (s.line, fmt(a), fmt(b), fmt(plant.shift_date(a)), plant.shift_of(a), plant.team_at(a), s.cause, s.component,
                     s.technician, s.comment, fmt(at), fmt(s.expected) if s.expected else None)).lastrowid
                if s.cause in plant.PANNES and now - at < timedelta(days=4):
                    self.log(at, "maint", "maintenance", "Qualification d'arrêt : création", f"Qualification d'arrêt n°{row}",
                             new=f"Machine : {s.line} · Début : {a:%d/%m/%Y %H:%M} · Cause : {s.cause} · Technicien : {s.technician}")

    def targets(self):
        """The targets chosen for the machines that received a wrong one."""
        choices = [("RIC1", 230, 250, None), ("PC01", 250, 400, None), ("PC02", 450, 500, "cancelled")]
        for line, received, chosen, cancelled in choices:
            # As the check does: from the first bags received at this target.
            first = next(r[3] for r in self.history.snapshots if r[1] == line and r[9] == received and r[12] > 0)
            at = plant.parse(first) + timedelta(minutes=40)
            undone = at + timedelta(hours=2) if cancelled else None
            self.conn.execute(
                "INSERT INTO TargetChoices (MachineId, ReceivedTarget, ChosenTarget, StartAt, ChosenBy, ChosenByName, ChosenAt,"
                " CancelledBy, CancelledAt) VALUES (?,?,?,?,'prod','Compte Resp. Production',?,?,?)",
                (line, received, chosen, first, fmt(at), "prod" if undone else None, fmt(undone) if undone else None))
            self.log(at, "prod", "conditionnement", "Cible choisie", line, old=f"{received} g reçue",
                     new=f"{chosen} g à partir du {plant.parse(first):%d/%m/%Y %H:%M}")
            if undone:
                self.log(undone, "prod", "conditionnement", "Choix de cible annulé", line, old=f"{chosen} g", new=f"{received} g reçue, à vérifier")

    # ---------- waste ----------

    def waste(self):
        conn, rnd, now, first = self.conn, self.rnd, self.now, self.start + timedelta(hours=9)
        reasons = defaultdict(list)
        for i, (kind, label) in enumerate(waste_reasons()):
            conn.execute("INSERT INTO WasteReasons (Kind, Label, IsActive, SortOrder) VALUES (?,?,1,?)", (kind, label, i))
            if label != "Autre":
                reasons[kind].append(label)
        # Used at first, since taken out of the list.
        retired, retired_on = "Palettisation", self.start + timedelta(days=12)
        conn.execute("INSERT INTO WasteReasons (Kind, Label, IsActive, SortOrder) VALUES ('Emballage',?,0,99)", (retired,))

        entries = []
        day = self.start
        while day <= plant.shift_date(now):
            for shift in (1, 2, 3):
                begin = plant.shift_start(day, shift)
                elapsed = (min(now, begin + timedelta(hours=8)) - begin).total_seconds() / 60
                if elapsed < 60:
                    continue
                made = {line: self.history.poste_kg.get((line, day, shift), 0) for line in LINES}
                team = plant.team_on(day, shift)
                # The Ricciarelli have no entry the last week: a sector without waste.
                lines = [l for l, kg in made.items() if kg > 500 and (l not in plant.NO_LOTS or (now - begin).days > 7)]
                for line in rnd.sample(lines, min(5, len(lines))):
                    kinds = reasons["Emballage"] + ([retired] if day < retired_on else [])
                    entries.append(("Emballage", day, shift, team, plant.SECTOR_OF[line], line,
                                    round(made[line] * rnd.uniform(0.002, 0.008), 1), rnd.choice(kinds), "",
                                    begin + timedelta(minutes=rnd.uniform(30, elapsed)), "oper." + team[-1].lower()))
                sector = rnd.choice(["Couscous", "Pate courte", "Pate longue"])
                kg = sum(v for l, v in made.items() if plant.SECTOR_OF[l] == sector)
                if kg > 500:
                    entries.append(("Produit", day, shift, team, sector, None, float(round(kg * rnd.uniform(0.003, 0.012))),
                                    rnd.choice(reasons["Produit"]), "", begin + timedelta(minutes=rnd.uniform(30, elapsed)),
                                    chef_login(team)))
            day += timedelta(days=1)

        # The entries with a story, by position from the newest or the oldest.
        entries.sort(key=lambda e: e[9])
        film = [i for i, e in enumerate(entries) if e[0] == "Emballage"]
        drafts, returned = set(film[-5:]), set(film[-9:-6])
        cancelled = {film[len(film) // 3], film[len(film) // 2]}
        late, outlier, other = film[-60], film[-40], film[-45]
        for i, entry in enumerate(entries):
            kind, day, shift, team, sector, line, quantity, reason, comment, at, by = entry
            if i == late:
                at, by, comment = at + timedelta(days=9), "prod", "Bon retrouvé après coup"
                at = min(at, now - timedelta(hours=2))
            elif i == outlier:
                quantity, comment = 780.0, "Bobine entière rebutée, mauvaise impression"
            elif i == other:
                reason, comment = "Autre", "Palette tombée au chargement"
            validator = "prod" if kind == "Produit" else chef_login(team)
            if by == "prod":
                validator = "admin"
            self.enter(kind, day, shift, team, sector, line, quantity, reason, comment, at, by, validator,
                       "Brouillon" if i in drafts else "Renvoyee" if i in returned else "Annulee" if i in cancelled else "Validee")

    def enter(self, kind, day, shift, team, sector, line, quantity, reason, comment, at, by, validator, status):
        now = self.now
        number = f"{quantity:g}".replace(".", ",")
        text = f"{line or sector} · {number} kg · {reason}" + (f" · {comment}" if comment else "")
        steps = [(at, by, "Saisie créée", "Brouillon", "")]
        done = min(now, at + timedelta(minutes=self.rnd.randint(20, 150)))
        if status == "Renvoyee":
            steps.append((done, validator, "Saisie renvoyée à l'auteur", "Renvoyee", "Quantité à vérifier avec le bon de pesée"))
        elif status != "Brouillon":
            steps.append((done, validator, "Saisie validée", "Validee", ""))
        if status == "Annulee":
            steps.append((done + timedelta(hours=6), "prod", "Saisie validée annulée", "Annulee", "Saisie en double"))
        by_status = {s[3]: s for s in steps}
        valid, back, cancel = (by_status.get(s) for s in ("Validee", "Renvoyee", "Annulee"))
        who = lambda step: (step[1], fmt(step[0])) if step else (None, None)
        last = steps[-1] if len(steps) > 1 else None
        entry = self.conn.execute(
            "INSERT INTO WasteEntries (Kind, ProductionDate, ShiftId, Team, Sector, MachineId, Quantity, Unit, Reason, Comment,"
            " Status, CreatedBy, CreatedAt, UpdatedBy, UpdatedAt, ValidatedBy, ValidatedAt, Version, ReturnedBy, ReturnedAt,"
            " ReturnComment, CancelledBy, CancelledAt, CancelReason) VALUES (?,?,?,?,?,?,?,'kg',?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
            (kind, fmt(day), shift, team, sector, line, quantity, reason, comment, status, by, fmt(at), *who(last), *who(valid),
             len(steps), *who(back), back[4] if back else None, *who(cancel), cancel[4] if cancel else None)).lastrowid
        for i, (when, login, action, state, note) in enumerate(steps):
            self.conn.execute(
                "INSERT INTO WasteRevisions (EntryId, Version, At, UserLogin, Action, Status, Snapshot, Note) VALUES (?,?,?,?,?,?,?,?)",
                (entry, i + 1, fmt(when), login, action, state, text, note))
            if now - when < timedelta(days=4) or state in ("Renvoyee", "Annulee"):
                self.log(when, login, "saisie-dechets", action, f"Saisie n°{entry}", note,
                         old=text if i else None, new=text if state != "Annulee" else "annulée")

    # ---------- audit ----------

    def audit(self):
        """The journal, from what was written above."""
        people = self.staff
        for s in people.sheets:
            for at, login, action, changes, note in s.revisions:
                if self.now - at < timedelta(days=5) or "corrigé" in action:
                    self.log(at, login, "pointage", action, f"{s.day:%d/%m/%Y} · {dict((x[0], x[1]) for x in plant.SHIFTS)[s.shift]} · {s.team}",
                             note, new=changes)
        for e, kind, since, _, reason, lifted_by, lifted_at in people.decisions:
            ban = kind == "Interdiction"
            self.log(since + timedelta(hours=9), "prod", "pointage",
                     "Heures sup. interdites" if ban else "Dérogation à la limite d'heures sup.", e.name, reason)
            if lifted_at:
                self.log(lifted_at + timedelta(hours=9), lifted_by, "pointage", "Interdiction d'heures sup. levée", e.name)
        for on, a, _, _, b, _, _, by, at, cancelled_by, cancelled_at in people.permutations:
            pair = f"{a.name} et {b.name}, {on:%d/%m/%Y}"
            self.log(at, by, "pointage", "Pointage : permutation", pair)
            if cancelled_at:
                self.log(cancelled_at, cancelled_by, "pointage", "Pointage : permutation annulée", pair)
        for e in (people.promoted, people.transferred):
            (_, team, function, *_), (since, new_team, new_function, *_) = e.postings
            self.log(since + timedelta(hours=8), "prod", "referentiels", "Affectation d'employé", e.name,
                     old=f"{team} · {function}", new=f"{new_team} · {new_function} · dès le {since:%d/%m/%Y}")
        self.conn.executemany(
            "INSERT INTO AuditLog (At, UserLogin, Module, Action, Target, Details, OldValue, NewValue, Workstation)"
            " VALUES (?,?,?,?,?,?,?,?,?)", [(*row, WORKSTATION) for row in sorted(self.journal, key=lambda r: r[0])])


def write(path, history, staff, maintenance, seed, demo=False):
    """A new application database at `path` (which must not exist)."""
    conn = sqlite3.connect(path)
    try:
        conn.execute("PRAGMA foreign_keys = ON")
        Application(conn, history, staff, maintenance, seed, demo).write()
        broken = conn.execute("PRAGMA foreign_key_check").fetchall()
        if broken:
            raise RuntimeError(f"foreign keys: {broken[:3]}")
    finally:
        conn.close()
