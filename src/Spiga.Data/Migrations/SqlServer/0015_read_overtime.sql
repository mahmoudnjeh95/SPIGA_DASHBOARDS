-- Version 15: the Responsable RH reads « Heures supplémentaires », and changes
-- nothing there (pointage:heures-sup-voir ; pointage:heures-sup still decides).
-- Given to the role created from the template « Responsable RH »: its code
-- stays when the role is renamed or its rights are changed. The page is one of
-- the module Pointage: a role whose pointage:voir was taken away stays out.
-- An administrator can give the right to other roles, or take it back, in
-- Utilisateurs et rôles. Giving a right already held does nothing, so the
-- script can run again.
-- Keep in step with Migrations/Sqlite/0015_read_overtime.sql.
INSERT INTO dbo.RoleGrants (RoleId, Permission)
SELECT r.Id, 'pointage:heures-sup-voir' FROM dbo.Roles r
WHERE r.Code = 'resp-rh' AND r.IsSystem = 0
  AND NOT EXISTS (SELECT 1 FROM dbo.RoleGrants x WHERE x.RoleId = r.Id AND x.Permission = 'pointage:heures-sup-voir');
