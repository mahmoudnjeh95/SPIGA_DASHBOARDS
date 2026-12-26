-- Version 16: the stop sheet of the chefs d'équipe, and the causes
-- of the calendar taken off by hand.
-- 1. They export « Fiche des arrêts (PDF) »: the stops of their team, as on
--    the page (the application limits the sheet to what the account sees).
--    The same roles as in version 14: the template « Chef d'équipe », and the
--    roles that fill the pointage of their team and validate the waste of
--    others without covering several teams. Only those that still see the
--    stop screens: a right an administrator took back is not worked around.
--    Nothing is taken away; a right already held stays as it is.
-- Keep in step with Migrations/Sqlite/0016_chef_stops.sql.
INSERT INTO dbo.RoleGrants (RoleId, Permission)
SELECT r.Id, 'maintenance:exporter'
FROM dbo.Roles r
WHERE r.IsSystem = 0
  AND EXISTS (SELECT 1 FROM dbo.RoleGrants v WHERE v.RoleId = r.Id AND v.Permission = 'maintenance:voir')
  AND (r.Code = 'chef-equipe'
       OR (EXISTS (SELECT 1 FROM dbo.RoleGrants a WHERE a.RoleId = r.Id AND a.Permission = 'pointage:saisir')
           AND EXISTS (SELECT 1 FROM dbo.RoleGrants b WHERE b.RoleId = r.Id AND b.Permission = 'saisie-dechets:valider')
           AND NOT EXISTS (SELECT 1 FROM dbo.RoleGrants c WHERE c.RoleId = r.Id AND c.Permission = 'vue-ensemble:equipes')))
  AND NOT EXISTS (SELECT 1 FROM dbo.RoleGrants x WHERE x.RoleId = r.Id AND x.Permission = 'maintenance:exporter');
GO

-- 2. A cause taken off by a person stays off: the slots of the Planification
--    that no longer explain this stop by themselves. By slot: another slot,
--    planned later over the same stop, gives its cause as before. Read with
--    the stop's own start, as the causes are (StopMatching).
IF OBJECT_ID('dbo.PlanCalendarRefusals') IS NULL
CREATE TABLE dbo.PlanCalendarRefusals (
    Id        INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    MachineId NVARCHAR(40)  NOT NULL,
    StopStart DATETIME2(0)  NOT NULL,
    StopEnd   DATETIME2(0)  NOT NULL,
    SlotId    INT           NOT NULL,
    RefusedAt DATETIME2(0)  NOT NULL,
    RefusedBy NVARCHAR(100) NOT NULL
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PlanCalendarRefusals_Start' AND object_id = OBJECT_ID('dbo.PlanCalendarRefusals'))
CREATE INDEX IX_PlanCalendarRefusals_Start ON dbo.PlanCalendarRefusals (StopStart, MachineId);
