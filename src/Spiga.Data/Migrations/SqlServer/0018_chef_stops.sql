-- Version 18: the stop screens of the chefs d'équipe.
-- 1. They export « Fiche des arrêts (PDF) »: the stops of their team, as on
--    the page (the application limits the sheet to what the account sees).
--    The same roles as in version 14: the template « Chef d'équipe », and the
--    roles that fill the pointage of their team and validate the waste of
--    others without covering several teams. Only those that still see the
--    stop screens: a right an administrator took back is not worked around.
--    Nothing is taken away; a right already held stays as it is.
-- Keep in step with Migrations/Sqlite/0018_chef_stops.sql.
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
