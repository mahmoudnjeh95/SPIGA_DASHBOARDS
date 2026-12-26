-- Version 13: targets to check (see the SQLite script for the details).
CREATE TABLE dbo.TargetChoices (
    Id             BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    MachineId      NVARCHAR(20)  NOT NULL,
    ReceivedTarget FLOAT         NOT NULL,
    ChosenTarget   FLOAT         NOT NULL,
    StartAt        DATETIME2(0)  NOT NULL,
    EndAt          DATETIME2(0)  NULL,
    ByWeight       BIT           NOT NULL DEFAULT 0,
    MeasuredWeight FLOAT         NULL,
    ChosenBy       NVARCHAR(40)  NOT NULL,
    ChosenByName   NVARCHAR(100) NOT NULL,
    ChosenAt       DATETIME2(0)  NULL,
    CancelledBy    NVARCHAR(40)  NULL,
    CancelledAt    DATETIME2(0)  NULL
);
CREATE INDEX IX_TargetChoices_Machine ON dbo.TargetChoices (MachineId, StartAt);
GO

INSERT INTO dbo.RoleGrants (RoleId, Permission)
SELECT DISTINCT v.RoleId, 'conditionnement:cible' FROM dbo.RoleGrants v
JOIN dbo.RoleGrants c ON c.RoleId = v.RoleId AND c.Permission = 'conditionnement:voir'
WHERE v.Permission = 'saisie-dechets:valider'
  AND NOT EXISTS (SELECT 1 FROM dbo.RoleGrants x WHERE x.RoleId = v.RoleId AND x.Permission = 'conditionnement:cible');
