"""
The demo plant: its machines, articles, rates, teams and postes. The only
definition of them for every script of this folder (seed.py, live_seed.py,
generate_seed_data.py). The rates, empty bags, TRS targets, breaks and team
rotation are the defaults of the application
(src/SpigaDashboards.Production/Models/AppSettings.cs); SeedDataTests checks
that they stay the same.

Everything here is fictional but the machine codes: names, addresses
(192.0.2.x is reserved for examples) and quantities.
"""
import os
import sys
from datetime import datetime, timedelta

HERE = os.path.dirname(os.path.abspath(__file__))
PRODUCTION_FILE = "spiga_dashboards.db"
APPLICATION_FILE = "spiga_suivi.db"

TS_FORMAT = "%Y-%m-%d %H:%M:%S"

# The console of Windows is not always UTF-8: an accent must not stop a seed.
for stream in (sys.stdout, sys.stderr):
    if hasattr(stream, "reconfigure"):
        stream.reconfigure(errors="replace")

# (MachineId, name, type, sector, address). MachineId == produzione.numero_linea.
MACHINES = [
    ("CC01", "Controle CC01", "CC", "Couscous", "192.0.2.30"),
    ("CC02", "Controle CC02", "CC", "Couscous", "192.0.2.31"),
    ("CC03", "Controle CC03", "CC", "Couscous", "192.0.2.38"),
    ("CC04", "Controle CC04", "CC", "Couscous", "192.0.2.39"),
    ("PC01", "Peseuse PC01", "PC", "Pate courte", "192.0.2.35"),
    ("PC02", "Peseuse PC02", "PC", "Pate courte", "192.0.2.36"),
    ("PC03", "Peseuse PC03", "PC", "Pate courte", "192.0.2.37"),
    ("PL01", "Ligne PL01", "PL", "Pate longue", "192.0.2.32"),
    ("PL02", "Ligne PL02", "PL", "Pate longue", "192.0.2.33"),
    ("PL03", "Ligne PL03", "PL", "Pate longue", "192.0.2.34"),
    ("RIC1", "Ricciarelli RIC1", "RIC", "Pate", "192.0.2.53"),
    ("RIC2", "Ricciarelli RIC2", "RIC", "Pate", "192.0.2.54"),
]
SECTOR_OF = {m[0]: m[3] for m in MACHINES}

SHIFTS = [(1, "Matin", 6, 14), (2, "Soir", 14, 22), (3, "Nuit", 22, 6)]

# Per line:
#   articles  (code, name, target g): only weights that have a rate below;
#   rates     target g -> (bags/min, empty bag g), as AppSettings.NominalRates;
#   speed     share of the rate the line really makes. Spread on purpose: with
#             the 45 % target of every machine, the TRS shows green, orange
#             (from 75 % of the target) and red lines;
#   stops     stops drawn per hour of production;
#   bias      usual over-weight in grams.
LINES = {
    "CC01": dict(articles=[("COUSCOUSFIN", "Couscous fin", 1000), ("COUSCOUSFIN", "Couscous fin", 800)],
                 rates={800: (60, 4), 1000: (60, 5)}, speed=0.76, stops=0.20, bias=2.1),
    "CC02": dict(articles=[("COUSCOUSMOYEN", "Couscous moyen", 1000), ("COUSCOUSMOYEN", "Couscous moyen", 500)],
                 rates={500: (60, 0), 1000: (60, 0)}, speed=0.60, stops=0.24, bias=1.2),
    "CC03": dict(articles=[("COUSCOUSGROS", "Couscous gros", 1000)],
                 rates={1000: (50, 6)}, speed=0.70, stops=0.18, bias=3.4),
    "CC04": dict(articles=[("COUSCOUSMOYEN", "Couscous moyen", 500), ("COUSCOUSFIN", "Couscous fin", 1000),
                           ("COUSCOUSFIN", "Couscous fin", 800)],
                 rates={500: (50, 8), 800: (50, 5), 1000: (50, 6)}, speed=0.48, stops=0.30, bias=0.6),
    "PC01": dict(articles=[("COQUILLETTES", "Coquillettes", 400)],
                 rates={400: (100, 0)}, speed=0.82, stops=0.14, bias=0.9),
    "PC02": dict(articles=[("FUSILLI", "Fusilli", 500)],
                 rates={500: (100, 0)}, speed=0.66, stops=0.16, bias=-0.4),
    "PC03": dict(articles=[("MACARONI", "Macaroni", 500), ("PENNE", "Penne", 500)],
                 rates={500: (100, 0)}, speed=0.47, stops=0.28, bias=1.7),
    "PL01": dict(articles=[("SPAGHETTI", "Spaghetti", 400)],
                 rates={400: (100, 5)}, speed=0.72, stops=0.22, bias=1.1),
    "PL02": dict(articles=[("TAGLIATELLE", "Tagliatelle", 400)],
                 rates={400: (100, 0)}, speed=0.55, stops=0.26, bias=0.3),
    "PL03": dict(articles=[("LINGUINE", "Linguine", 500), ("SPAGHETTI", "Spaghetti", 500)],
                 rates={500: (100, 0)}, speed=0.33, stops=0.40, bias=2.6),
    "RIC1": dict(articles=[("PENNE", "Penne", 250)],
                 rates={250: (150, 0)}, speed=0.62, stops=0.20, bias=0.8),
    "RIC2": dict(articles=[("FARFALLE", "Farfalle", 250)],
                 rates={250: (150, 0)}, speed=0.42, stops=0.32, bias=1.0),
}
# The Ricciarelli collector writes no lot: only the running average.
NO_LOTS = {"RIC1", "RIC2"}
TRS_TARGET = 45

# Paramètres › Lignes defaults (DashboardLine.cs); also the lines of the staff.
DASHBOARD_LINES = [
    ("CC1", "Couscous", ["CC03", "CC04"], []),
    ("CC2", "Couscous", ["CC01", "CC02"], []),
    ("PC1", "Pate courte", ["RIC1"], ["RIC B PC"]),
    ("PC2", "Pate courte", ["PC01", "PC02", "PC03"], []),
    ("PL1+PL2", "Pate longue", ["RIC2", "PL03", "PL02", "PL01"], []),
]

# Planned breaks: minute of the day, 20 min each (two per poste).
BREAKS = [600, 820, 1080, 1300, 120, 340]
BREAK_MINUTES = 20
STOP_THRESHOLD = 5

# AppSettings.TeamRotationSettings defaults (8-day cycle from 01/11/2026).
TEAMS = ["Equipe D", "Equipe B", "Equipe C", "Equipe A"]
ROTATION_START = datetime(2026, 11, 1)
CYCLE = [(2, 0, 3), (1, 2, 0), (1, 2, 0), (3, 1, 2), (3, 1, 2), (0, 3, 1), (0, 3, 1), (2, 0, 3)]

# (code, weight in the draw, min minutes, max minutes) - codes of
# Models/Planning.cs. OPERATEUR also comes from the pointage: an absent
# conducteur nobody replaced.
CAUSES = [
    ("REGLAGE", 20, 6, 18), ("EMBALL", 15, 6, 16), ("MATIERE", 12, 6, 25), ("FORMAT", 5, 20, 45),
    ("MECA", 11, 15, 80), ("ELEC", 5, 12, 60), ("PNEU", 4, 10, 40), ("QUALITE", 7, 6, 15),
    ("NETT", 8, 10, 30), ("OPERATEUR", 3, 6, 15), ("PAUSE", 3, 6, 12),
]
PANNES = {"MECA", "ELEC", "PNEU"}
COMPONENTS = {
    "MECA": ["Mâchoires de soudure", "Convoyeur", "Chaîne de transfert", "Tapis", "Doseur / peseuse"],
    "ELEC": ["Capteur", "Moteur", "Automate"],
    "PNEU": ["Vérin", "Mâchoires de soudure"],
}
TECHNICIANS = ["Technicien 1", "Technicien 2", "Technicien 3", "Technicien 4"]
COMMENTS = {
    "MECA": ["Résistance de soudure remplacée", "Courroie retendue", "Roulement changé", "Guide film réaligné"],
    "ELEC": ["Cellule de détection remplacée", "Variateur réarmé", "Connecteur resserré"],
    "PNEU": ["Fuite d'air sur le vérin, joint changé", "Électrovanne remplacée"],
    "REGLAGE": ["Réglage de la dose", "Centrage du film", "Réglage température de soudure"],
    "EMBALL": ["Changement de bobine", "Attente cartons", "Film mal enroulé"],
    "MATIERE": ["Trémie vide, attente produit", "Attente séchoir"],
    "FORMAT": ["Changement de format", "Changement d'article"],
    "QUALITE": ["Contrôle poids", "Prélèvement laboratoire"],
    "NETT": ["Nettoyage peseuse", "Nettoyage fin de lot"],
    "OPERATEUR": ["Opérateur appelé sur une autre ligne"],
    "PAUSE": ["Réunion d'équipe"],
}


def fmt(t):
    return t.strftime(TS_FORMAT)


def parse(text):
    return datetime.strptime(text[:19], TS_FORMAT)


def midnight(t):
    return t.replace(hour=0, minute=0, second=0, microsecond=0)


def article_code(code):
    """Stiavelli article codes are CHAR(20), zero-padded on the left."""
    return code.rjust(20, "0")[:20]


def shift_of(t):
    return 1 if 6 <= t.hour < 14 else 2 if 14 <= t.hour < 22 else 3


def shift_date(t):
    """Production day: the Nuit after midnight belongs to the day before."""
    return midnight(t - timedelta(days=1) if t.hour < 6 else t)


def shift_start(day, shift):
    return day + timedelta(hours=(6, 14, 22)[shift - 1])


def team_on(day, shift):
    return TEAMS[CYCLE[(day - ROTATION_START).days % len(CYCLE)][shift - 1]]


def team_at(t):
    return team_on(shift_date(t), shift_of(t))


def break_minutes(start, end):
    """Planned-break minutes inside [start, end)."""
    total, day = 0.0, midnight(start)
    while day < end:
        for minute in BREAKS:
            a = day + timedelta(minutes=minute)
            b = a + timedelta(minutes=BREAK_MINUTES)
            total += max(0.0, (min(b, end) - max(a, start)).total_seconds() / 60)
        day += timedelta(days=1)
    return total


def net_minutes(start, end):
    return (end - start).total_seconds() / 60 - break_minutes(start, end)


def poste_pieces(start, end):
    """[start, end) cut at 06:00 / 14:00 / 22:00, as StopDetector does: one
    piece per team, without those of less than a minute out of the breaks."""
    pieces, t = [], start
    while t < end:
        boundary = shift_start(shift_date(t), shift_of(t)) + timedelta(hours=8)
        piece = (t, min(end, boundary))
        if net_minutes(*piece) >= 1:
            pieces.append(piece)
        t = boundary
    return pieces


def pick_cause(rnd):
    """(code, minutes) of an unplanned stop."""
    code, _, low, high = rnd.choices(CAUSES, weights=[c[1] for c in CAUSES])[0]
    return code, rnd.randint(low, high)


def cause_details(rnd, cause):
    """(component, technician, comment) as the qualification form saves them."""
    panne = cause in PANNES
    return (rnd.choice(COMPONENTS[cause]) if panne else None,
            rnd.choice(TECHNICIANS) if panne else None,
            rnd.choice(COMMENTS[cause]) if rnd.random() < 0.7 else None)
