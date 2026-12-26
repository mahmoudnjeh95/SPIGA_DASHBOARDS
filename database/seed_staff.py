"""
The people of the demo application database: 34 per team, their pointage
sheets, replacements, permutations and overtime. Every name is made up.
"""
import random
from collections import defaultdict
from datetime import timedelta

import plant
from plant import fmt

FIRST_NAMES = ("Ali Sami Mourad Nizar Hatem Walid Karim Fathi Ridha Anis Bilel Chokri Imed Lotfi Mehdi Slim Tarek "
               "Yassine Zied Sonia Amel Leila Hanen Rim Olfa Nadia Skander Farès").split()
LAST_NAMES = ("Belvaro Kastani Ormeda Trinval Zelmari Dorvane Milosk Farvel Quental Sorbane Valdrin Hostaly Brevane "
              "Lunetti Pavrel Corvigne Taldor Nerval Ostrane Jorvik Melquar Ravelin Syldane Wendorf Ambrel").split()
LONG_NAME = "Abderrahmane-Mohamed Ben Abdelkader Kastani-Ormeda du Quental"
ACCENTED_NAME = "Éloïse Trinval-Léandré"
HOMONYM = "Sami Belvaro"
MONTHLY_LIMIT_HOURS = 20


class Employee:
    def __init__(self, id_, name, matricule, start, team, function, machine=None, line=None):
        self.id, self.name, self.matricule = id_, name, matricule
        self.postings = [(start, team, function, machine, line)]
        self.inactive_from = None

    def posting(self, day):
        return max((p for p in self.postings if p[0] <= day), key=lambda p: p[0], default=None)

    def active(self, day):
        return self.inactive_from is None or day < self.inactive_from

    def in_team(self, day, team):
        p = self.posting(day)
        return self.active(day) and p is not None and p[1] == team


class Line:
    """One row of a sheet, with the columns of AttendanceLines."""

    def __init__(self, employee, day, status="Present"):
        _, self.home, self.function, self.machine, self.line = employee.posting(day)
        self.employee, self.status, self.absence = employee, status, None
        self.entry = self.exit = None
        self.renfort, self.replaces = False, None
        self.acting = (None, None, None, None)          # function, machine, line, from


class Sheet:
    def __init__(self, day, shift, team, status):
        self.day, self.shift, self.team, self.status = day, shift, team, status
        self.start = plant.shift_start(day, shift)
        self.end = self.start + timedelta(hours=8)
        self.lines, self.revisions = [], []             # revisions: (at, login, action, changes, note)

    @property
    def chef(self):
        return chef_login(self.team)


def chef_login(team):
    return "chef." + team[-1].lower()


class Staff:
    def __init__(self, now, start, seed):
        self.now, self.start, self.today = now, start, plant.shift_date(now)
        self.rnd = random.Random(seed + 101)
        self.employees, self.sheets = [], []
        self.permutations, self.decisions = [], []
        self.uncovered = []                             # (machine, poste start): nobody to run it
        self.overtime = defaultdict(int)                # (employee, year, month) -> minutes
        self._hire()
        self._cast()
        self._absences()
        self._point()

    # ---------- people ----------

    def _hire(self):
        names = [f"{a} {b}" for a in FIRST_NAMES for b in LAST_NAMES]
        names.remove(HOMONYM)
        self.rnd.shuffle(names)
        machines = [m[0] for m in plant.MACHINES]
        for team in plant.TEAMS:
            posts = [("ChefConditionnement", None, None)]
            posts += [("ChefLigne", None, i + 1) for i in range(len(plant.DASHBOARD_LINES))]
            posts += [(f, m, None) for m in machines for f in ("Conducteur", "Emballage")]
            posts += [("Nettoyage", None, None)] * 2 + [("MiseEnCarton", None, None)] * 2
            for function, machine, line in posts:
                id_ = len(self.employees) + 1
                self.employees.append(Employee(id_, names.pop(), f"M{1000 + id_}", self.start, team, function, machine, line))

    def _pick(self, team, function, machine=None, index=0):
        found = [e for e in self.employees if e.postings[0][1:3] == (team, function) and machine in (None, e.postings[0][3])]
        return found[index]

    def _cast(self):
        """The people with a story."""
        d, b, c, a = plant.TEAMS
        self._pick(a, "Emballage", "PC02").name = HOMONYM          # two people, one name
        self._pick(b, "Conducteur", "PL01").name = HOMONYM
        self._pick(c, "Emballage", "CC01").name = LONG_NAME
        self._pick(d, "Conducteur", "CC02").name = ACCENTED_NAME
        self._pick(b, "MiseEnCarton").matricule = ""                # no matricule yet
        # Left 15 days ago; the packer of his machine took his post.
        left = self.today - timedelta(days=15)
        self.leaver, self.promoted = self._pick(a, "Conducteur", "PL02"), self._pick(a, "Emballage", "PL02")
        self.leaver.inactive_from = left
        self.promoted.postings.append((left, a, "Conducteur", "PL02", None))
        # Moved to another team 10 days ago.
        self.transferred = self._pick(c, "Nettoyage")
        self.transferred.postings.append((self.today - timedelta(days=10), d, "Nettoyage", None, None))
        # The rules of « À traiter ».
        self.often_late = self._pick(b, "Emballage", "CC03")
        self.often_absent = self._pick(d, "Emballage", "PC03")
        self.leaves_early = self._pick(c, "MiseEnCarton")
        # Overtime: just under the limit, over it (dérogation), forbidden,
        # forbidden then allowed again.
        self.near_limit = self._pick(a, "Conducteur", "CC02")
        self.over_limit = self._pick(b, "Conducteur", "PC01")
        self.banned = self._pick(d, "Nettoyage")
        self.unbanned = self._pick(b, "Nettoyage")
        self.special = {e.id for e in (self.often_late, self.often_absent, self.leaves_early, self.near_limit,
                                       self.over_limit, self.banned)}
        month = self.today.replace(day=1)
        month_end = (month + timedelta(days=32)).replace(day=1) - timedelta(days=1)
        day = timedelta(days=1)
        self.decisions = [
            (self.banned, "Interdiction", self.today - 10 * day, None, "Repos demandé par le médecin", None, None),
            (self.unbanned, "Interdiction", self.today - 30 * day, None, "Trop d'heures le mois dernier", "prod", self.today - 3 * day),
            (self.over_limit, "Derogation", month, month_end, "Pic de commandes de fin d'année", None, None),
        ]
        # Permutations of the conducteurs of CC01 (Matin <-> Après-midi):
        # one worked, one cancelled, one tomorrow.
        for offset, cancelled in ((-6, False), (-3, True), (1, False)):
            on = self.today + timedelta(days=offset)
            teams = [plant.team_on(on, 1), plant.team_on(on, 2)]
            people = [self._pick(t, "Conducteur", "CC01") for t in teams]
            made = min(self.now, on - timedelta(hours=14))
            self.permutations.append((on, people[0], teams[0], 1, people[1], teams[1], 2, "prod", made,
                                      "prod" if cancelled else None, made + timedelta(hours=3) if cancelled else None))

    # ---------- absences ----------

    def _absences(self):
        """In spells, not random days: 1 to 10 days with one reason."""
        self.absent = {}                                # (employee id, day) -> code
        rnd, days = self.rnd, (self.today - self.start).days + 1
        busy = {(p[i].id, p[0]) for p in self.permutations for i in (1, 4)}
        for e in self.employees:
            if e.id in self.special:
                continue
            day = self.start + timedelta(days=rnd.randint(0, 70))
            while day <= self.today:
                code, length = rnd.choice([("A", 1), ("A", 1), ("M", rnd.randint(2, 5)), ("M", rnd.randint(1, 3)),
                                           ("C", rnd.randint(4, 8)), ("AT", rnd.randint(5, 10))])
                for i in range(length):
                    if (e.id, day + timedelta(days=i)) not in busy:
                        self.absent[e.id, day + timedelta(days=i)] = code
                day += timedelta(days=length + rnd.randint(20, 80))
        for day in self._worked_days(self.often_absent, days)[1:12:4]:
            self.absent[self.often_absent.id, day] = "A"

    def _worked_days(self, employee, days):
        """The last finished days his team worked, newest first."""
        out = []
        for back in range(1, days):
            day = self.today - timedelta(days=back)
            p = employee.posting(day)
            if p and any(plant.team_on(day, s) == p[1] for s in (1, 2, 3)):
                out.append(day)
        return out

    # ---------- the sheets ----------

    def _point(self):
        late_days = set(self._worked_days(self.often_late, 30)[:4])
        early_days = set(self._worked_days(self.leaves_early, 30)[1:9:3])
        extra = {self.near_limit.id: 19 * 60 + 30, self.over_limit.id: 23 * 60}
        month = self.today.replace(day=1)
        worked = {e.id: [d for d in self._worked_days(e, 40) if d >= month] for e in (self.near_limit, self.over_limit)}
        day = self.start
        while day <= self.today:
            for shift in (1, 2, 3):
                end = plant.shift_start(day, shift) + timedelta(hours=8)
                back = (self.today - day).days
                # Not over yet: left to point. Yesterday's Après-midi: forgotten.
                if end > self.now or (back, shift) == (1, 2):
                    continue
                team = plant.team_on(day, shift)
                sheet = Sheet(day, shift, team, "Brouillon" if (back, shift) == (2, 1) else "Validee")
                for e in self.employees:
                    if e.in_team(day, team):
                        sheet.lines.append(self._line(sheet, e, late_days, early_days, extra, worked))
                self._permute(sheet)
                self._cover(sheet)
                self._sign(sheet, back)
                self.sheets.append(sheet)
            day += timedelta(days=1)

    def _line(self, sheet, e, late_days, early_days, extra, worked):
        rnd, line = self.rnd, Line(e, sheet.day)
        code = self.absent.get((e.id, sheet.day))
        if code:
            line.status, line.absence = "Absent", code
            return line
        line.entry, line.exit = sheet.start, sheet.end
        if e is self.often_late and sheet.day in late_days:
            line.entry += timedelta(minutes=rnd.choice([10, 15, 25]))
        elif e is self.leaves_early and sheet.day in early_days:
            line.exit -= timedelta(minutes=rnd.choice([45, 60, 90]))
        elif e.id in extra:
            days = worked[e.id]
            if sheet.day in days:
                # Shared out over the days worked since the 1st, in 5 minutes.
                share, i = extra[e.id] / len(days), days[::-1].index(sheet.day)
                minutes = min(240, (int(share * (i + 1)) // 5 - int(share * i) // 5) * 5)
                line.exit += timedelta(minutes=minutes)
                self._add_overtime(e, sheet.day, minutes)
        elif e.id not in self.special:
            if rnd.random() < 0.025:
                line.entry += timedelta(minutes=rnd.choice([10, 20, 45]))
            minutes = rnd.choice([30, 45, 60, 90, 120])
            if rnd.random() < 0.04 and self._overtime_of(e, sheet.day) + minutes <= 600:
                line.exit += timedelta(minutes=minutes)
                self._add_overtime(e, sheet.day, minutes)
        return line

    def _overtime_of(self, e, day):
        return self.overtime[e.id, day.year, day.month]

    def _add_overtime(self, e, day, minutes):
        self.overtime[e.id, day.year, day.month] += minutes

    def _permute(self, sheet):
        for on, a, team_a, shift_a, b, team_b, shift_b, *_, cancelled in self.permutations:
            if on != sheet.day or cancelled:
                continue
            for out, came, team, shift in ((a, b, team_a, shift_a), (b, a, team_b, shift_b)):
                if (sheet.team, sheet.shift) != (team, shift):
                    continue
                gone = next(l for l in sheet.lines if l.employee is out)
                gone.status, gone.absence, gone.entry, gone.exit = "Ailleurs", None, None, None
                line = Line(came, sheet.day)
                line.renfort, line.entry, line.exit = True, sheet.start, sheet.end
                sheet.lines.append(line)

    def _cover(self, sheet):
        """Who holds the post of an absent conducteur or chef d'équipe."""
        rnd = self.rnd
        for gone in [l for l in sheet.lines if l.status == "Absent" and l.function in ("Conducteur", "ChefLigne")]:
            if rnd.random() < 0.2:
                if gone.function == "Conducteur":
                    self.uncovered.append((gone.machine, sheet.start))
                continue
            below = "Emballage" if gone.function == "Conducteur" else "Conducteur"
            free = [l for l in sheet.lines if l.status == "Present" and l.function == below and not l.renfort and l.replaces is None]
            helper = None
            if gone.function == "Conducteur" and sheet.shift == 2 and rnd.random() < 0.8:
                helper = self._renfort(sheet)
            if helper is None:
                if not free:
                    continue
                # The same few are asked first, as in life.
                helper = free[min(len(free) - 1, int(rnd.expovariate(0.6)))]
            helper.replaces = gone.employee.id
            helper.acting = (gone.function, gone.machine, gone.line,
                             max(sheet.start, helper.entry) if rnd.random() < 0.8 else sheet.start + timedelta(hours=1))

    def _renfort(self, sheet):
        """A conducteur of the team at rest: his whole poste is overtime."""
        working = {plant.team_on(sheet.day, s) for s in (1, 2, 3)}
        rest = [e for e in self.employees if e.active(sheet.day) and e.posting(sheet.day)[1] not in working
                and e.posting(sheet.day)[2] == "Conducteur" and e.id not in self.special
                and (e.id, sheet.day) not in self.absent and self._overtime_of(e, sheet.day) + 480 <= 1100]
        if not rest:
            return None
        e = self.rnd.choice(rest)
        line = Line(e, sheet.day)
        line.renfort, line.entry, line.exit = True, sheet.start, sheet.end
        self._add_overtime(e, sheet.day, 480)
        sheet.lines.append(line)
        return line

    def _sign(self, sheet, back):
        absent = sum(l.status == "Absent" for l in sheet.lines)
        here = sum(l.status == "Present" for l in sheet.lines)
        summary = f"{here} présents, {absent} absents"
        saved = sheet.start + timedelta(minutes=self.rnd.randint(20, 90))
        sheet.revisions.append((saved, sheet.chef, "Pointage enregistré", summary, ""))
        if sheet.status == "Validee":
            sheet.revisions.append((sheet.end + timedelta(minutes=self.rnd.randint(-8, 0)), sheet.chef,
                                    "Pointage validé", summary, ""))
        if sheet.status == "Validee" and (back, sheet.shift) in ((4, 1), (9, 3), (17, 2)):
            sheet.revisions.append((sheet.end + timedelta(hours=5), "prod", "Pointage validé corrigé",
                                    "Heure de sortie corrigée pour une personne", "Erreur de saisie signalée par le chef d'équipe"))

    # ---------- into the database ----------

    def write(self, conn):
        installed = fmt(self.start)
        for name, _, machines, _ in plant.DASHBOARD_LINES:
            conn.execute("INSERT INTO StaffLines (Name, Machines) VALUES (?,?)", (name, ",".join(machines)))
        for e in self.employees:
            conn.execute("INSERT INTO StaffEmployees (Id, Matricule, FullName, IsActive, InactiveFrom) VALUES (?,?,?,?,?)",
                         (e.id, e.matricule, e.name, 0 if e.inactive_from else 1, fmt(e.inactive_from) if e.inactive_from else None))
            for since, team, function, machine, line in e.postings:
                conn.execute(
                    "INSERT INTO StaffPostings (EmployeeId, ValidFrom, Team, Function, MachineId, LineId, CreatedBy, CreatedAt)"
                    " VALUES (?,?,?,?,?,?,'prod',?)", (e.id, fmt(since), team, function, machine, line, max(installed, fmt(since))))
        for s in self.sheets:
            first, last = s.revisions[0], s.revisions[-1]
            valid = s.revisions[1] if s.status == "Validee" else None
            sheet_id = conn.execute(
                "INSERT INTO AttendanceSheets (ProductionDate, ShiftId, Team, Status, Version, CreatedBy, CreatedAt,"
                " UpdatedBy, UpdatedAt, ValidatedBy, ValidatedAt) VALUES (?,?,?,?,?,?,?,?,?,?,?)",
                (fmt(s.day), s.shift, s.team, s.status, len(s.revisions), first[1], fmt(first[0]), last[1], fmt(last[0]),
                 valid[1] if valid else None, fmt(valid[0]) if valid else None)).lastrowid
            conn.executemany(
                "INSERT INTO AttendanceLines (SheetId, EmployeeId, FullName, Function, HomeTeam, IsRenfort, Status, Absence,"
                " EntryAt, ExitAt, MachineId, LineId, ReplacesEmployeeId, ActingFunction, ActingMachineId, ActingLineId, ActingFrom)"
                " VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                [(sheet_id, l.employee.id, l.employee.name, l.function, l.home, int(l.renfort), l.status, l.absence,
                  fmt(l.entry) if l.entry else None, fmt(l.exit) if l.exit else None, l.machine, l.line, l.replaces,
                  *l.acting[:3], fmt(l.acting[3]) if l.acting[3] else None) for l in s.lines])
            conn.executemany(
                "INSERT INTO AttendanceRevisions (SheetId, Version, At, UserLogin, Action, Changes, Note) VALUES (?,?,?,?,?,?,?)",
                [(sheet_id, i + 1, fmt(at), login, action, changes, note)
                 for i, (at, login, action, changes, note) in enumerate(s.revisions)])
        for on, a, team_a, shift_a, b, team_b, shift_b, by, at, cancelled_by, cancelled_at in self.permutations:
            conn.execute(
                "INSERT INTO AttendancePermutations (ProductionDate, EmployeeA, NameA, TeamA, ShiftA, EmployeeB, NameB, TeamB,"
                " ShiftB, CreatedBy, CreatedAt, CancelledBy, CancelledAt) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?)",
                (fmt(on), a.id, a.name, team_a, shift_a, b.id, b.name, team_b, shift_b, by, fmt(at), cancelled_by,
                 fmt(cancelled_at) if cancelled_at else None))
        for e, kind, since, until, reason, lifted_by, lifted_at in self.decisions:
            conn.execute(
                "INSERT INTO OvertimeDecisions (EmployeeId, Kind, FromDate, ToDate, Reason, CreatedBy, CreatedAt, LiftedBy, LiftedAt)"
                " VALUES (?,?,?,?,?,'prod',?,?,?)",
                (e.id, kind, fmt(since), fmt(until) if until else None, reason, fmt(since + timedelta(hours=9)), lifted_by,
                 fmt(lifted_at + timedelta(hours=9)) if lifted_at else None))
