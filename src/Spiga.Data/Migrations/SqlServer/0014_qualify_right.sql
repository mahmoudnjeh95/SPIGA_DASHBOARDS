-- Version 14: qualifying the stops is a right of its own.
-- maintenance:saisir gave both « Qualification des arrêts » and
-- « Planification des arrêts »; it now gives the planning only, and
-- maintenance:qualifier the qualification.
-- 1. Every role that had both keeps both.
-- 2. The chefs d'équipe see the stop screens and qualify (the stops of their
--    team: the application limits them to it), without the planning:
--    - the role created from the template « Chef d'équipe »: its code stays
--      when the role is renamed or its rights are changed;
--    - the roles made by hand or copied from it, known by what they do: they
--      fill the pointage of their team and validate the waste of others, and
--      do not cover several teams (vue-ensemble:equipes: a responsable).
-- Nothing is taken away; giving a right already held does nothing, so the
-- script can run again. An administrator can take the rights back in
-- Utilisateurs et rôles.
-- Keep in step with Migrations/Sqlite/0014_qualify_right.sql.
INSERT INTO dbo.RoleGrants (RoleId, Permission)
SELECT g.RoleId, 'maintenance:qualifier' FROM dbo.RoleGrants g
WHERE g.Permission = 'maintenance:saisir'
  AND NOT EXISTS (SELECT 1 FROM dbo.RoleGrants x WHERE x.RoleId = g.RoleId AND x.Permission = 'maintenance:qualifier');

INSERT INTO dbo.RoleGrants (RoleId, Permission)
SELECT r.Id, p.Permission
FROM dbo.Roles r
CROSS JOIN (SELECT 'maintenance:voir' AS Permission UNION ALL SELECT 'maintenance:qualifier') p
WHERE r.IsSystem = 0
  AND (r.Code = 'chef-equipe'
       OR (EXISTS (SELECT 1 FROM dbo.RoleGrants a WHERE a.RoleId = r.Id AND a.Permission = 'pointage:saisir')
           AND EXISTS (SELECT 1 FROM dbo.RoleGrants b WHERE b.RoleId = r.Id AND b.Permission = 'saisie-dechets:valider')
           AND NOT EXISTS (SELECT 1 FROM dbo.RoleGrants c WHERE c.RoleId = r.Id AND c.Permission = 'vue-ensemble:equipes')))
  AND NOT EXISTS (SELECT 1 FROM dbo.RoleGrants x WHERE x.RoleId = r.Id AND x.Permission = p.Permission);
