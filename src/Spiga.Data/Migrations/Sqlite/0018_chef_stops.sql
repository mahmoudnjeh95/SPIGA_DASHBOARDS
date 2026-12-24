-- Version 18: the stop sheet of the chefs d'équipe, and the causes
-- of the calendar taken off by hand.
-- 1. They export « Fiche des arrêts (PDF) »: the stops of their team, as on
--    the page (the application limits the sheet to what the account sees).
--    The same roles as in version 14: the template « Chef d'équipe », and the
--    roles that fill the pointage of their team and validate the waste of
--    others without covering several teams. Only those that still see the
--    stop screens: a right an administrator took back is not worked around.
--    Nothing is taken away; a right already held stays as it is.
-- Keep in step with Migrations/SqlServer/0018_chef_stops.sql.
INSERT OR IGNORE INTO RoleGrants (RoleId, Permission)
SELECT r.Id, 'maintenance:exporter'
FROM Roles r
WHERE r.IsSystem = 0
  AND EXISTS (SELECT 1 FROM RoleGrants v WHERE v.RoleId = r.Id AND v.Permission = 'maintenance:voir')
  AND (r.Code = 'chef-equipe'
       OR (EXISTS (SELECT 1 FROM RoleGrants a WHERE a.RoleId = r.Id AND a.Permission = 'pointage:saisir')
           AND EXISTS (SELECT 1 FROM RoleGrants b WHERE b.RoleId = r.Id AND b.Permission = 'saisie-dechets:valider')
           AND NOT EXISTS (SELECT 1 FROM RoleGrants c WHERE c.RoleId = r.Id AND c.Permission = 'vue-ensemble:equipes')));

-- 2. A cause taken off by a person stays off: the slots of the Planification
--    that no longer explain this stop by themselves. By slot: another slot,
--    planned later over the same stop, gives its cause as before. Read with
--    the stop's own start, as the causes are (StopMatching).
CREATE TABLE IF NOT EXISTS PlanCalendarRefusals (
    Id        INTEGER PRIMARY KEY AUTOINCREMENT,
    MachineId TEXT    NOT NULL,
    StopStart TEXT    NOT NULL,
    StopEnd   TEXT    NOT NULL,
    SlotId    INTEGER NOT NULL,
    RefusedAt TEXT    NOT NULL,
    RefusedBy TEXT    NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_PlanCalendarRefusals_Start ON PlanCalendarRefusals (StopStart, MachineId);
