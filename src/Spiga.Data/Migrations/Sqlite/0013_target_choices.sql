-- Version 13: targets (cibles) to check. A machine set on a target that is
-- not in Paramètres › Cadences is flagged; the person in charge chooses the
-- right one. One row per choice: what the machine sent (ReceivedTarget) from
-- StartAt until its target changed counts as ChosenTarget. stats is never
-- changed. A cancelled choice is kept (who, when).
-- ByWeight = 1: the target is in the list but the packs weigh something else
-- (MeasuredWeight) from StartAt to EndAt. Written by the application when it
-- finds it, ChosenAt NULL until someone chooses (ChosenTarget = the one
-- received when it was right).
-- The date this version is applied (SchemaVersion) is also the date the check
-- starts from: the figures of the days before are left as they were.
-- The new right conditionnement:cible goes to the roles that validate waste
-- entries (chefs d'équipe, production managers).
-- Keep in step with Migrations/SqlServer/0013_target_choices.sql.
CREATE TABLE TargetChoices (
    Id             INTEGER PRIMARY KEY AUTOINCREMENT,
    MachineId      TEXT    NOT NULL,
    ReceivedTarget REAL    NOT NULL,
    ChosenTarget   REAL    NOT NULL,
    StartAt        TEXT    NOT NULL,
    EndAt          TEXT    NULL,
    ByWeight       INTEGER NOT NULL DEFAULT 0,
    MeasuredWeight REAL    NULL,
    ChosenBy       TEXT    NOT NULL,
    ChosenByName   TEXT    NOT NULL,
    ChosenAt       TEXT    NULL,
    CancelledBy    TEXT    NULL,
    CancelledAt    TEXT    NULL
);
CREATE INDEX IX_TargetChoices_Machine ON TargetChoices (MachineId, StartAt);

INSERT OR IGNORE INTO RoleGrants (RoleId, Permission)
SELECT DISTINCT v.RoleId, 'conditionnement:cible' FROM RoleGrants v
JOIN RoleGrants c ON c.RoleId = v.RoleId AND c.Permission = 'conditionnement:voir'
WHERE v.Permission = 'saisie-dechets:valider';
