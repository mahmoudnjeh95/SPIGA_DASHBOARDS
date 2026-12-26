/* Local live copy of the Stiavelli production database (stats).
   Run by Install-StatsLive.ps1 in the database it has just created. Safe to
   run again. Same columns and types as stats, checked on 2026-12-26, without
   IDENTITY: the values come from stats. The indexes are those of stats. */
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID('dbo.produzione', 'U') IS NULL
CREATE TABLE dbo.produzione (
    progressivo              bigint       NOT NULL CONSTRAINT PK_produzione PRIMARY KEY CLUSTERED,
    ID_produzione            char(43)     NULL,
    numero_linea             char(4)      NULL,
    tempo_inizio             datetime     NULL,
    tempo_fine               datetime     NULL,
    terminata                bit          NULL,
    codice_articolo          char(20)     NULL,
    operatore                char(3)      NULL,
    turno                    smallint     NULL,
    linea_produzione         char(10)     NULL,
    peso_netto_impostato     smallint     NULL,
    peso_max_registrato      decimal(6,1) NULL,
    peso_min_registrato      decimal(6,1) NULL,
    totale_confezioni        int          NULL,
    confezioni_sotto_toll    int          NULL,
    confezioni_ok            int          NULL,
    confezioni_sopra_toll    int          NULL,
    confezioni_indeterminate int          NULL,
    media_totale             decimal(6,1) NULL,
    deviazione_std           decimal(6,1) NULL,
    espulsi_metal            int          NULL
);

IF OBJECT_ID('dbo.lotto', 'U') IS NULL
CREATE TABLE dbo.lotto (
    ID_lotto                 bigint       NOT NULL CONSTRAINT PK_lotto PRIMARY KEY CLUSTERED,
    ID_produzione            char(43)     NULL,
    ora_inizio               datetime     NULL,
    ora_fine                 datetime     NULL,
    progressivo_lotto        int          NULL,
    dimensione               int          NULL,
    soglia_TU1               decimal(6,1) NULL,
    campioni_controllo_toll  int          NULL,
    campioni_controllo_media int          NULL,
    conf_minori_TU1          int          NULL,
    deviazione_std           decimal(6,1) NULL,
    media_effettiva          decimal(6,1) NULL,
    media_corretta           decimal(6,1) NULL,
    lotto_conforme           bit          NULL,
    flag_media_corretta      tinyint      NULL,
    flag_non_conformita      tinyint      NULL,
    completo                 bit          NULL
);

IF OBJECT_ID('dbo.Machines', 'U') IS NULL
CREATE TABLE dbo.Machines (
    MachineId   varchar(10)  NOT NULL CONSTRAINT PK_Machines PRIMARY KEY,
    MachineName nvarchar(50) NOT NULL,
    MachineType varchar(5)   NOT NULL,
    Sector      varchar(20)  NOT NULL,
    IPAddress   varchar(15)  NOT NULL,
    IsActive    bit          NOT NULL
);

IF OBJECT_ID('dbo.Products', 'U') IS NULL
CREATE TABLE dbo.Products (
    ProductId            int           NOT NULL CONSTRAINT PK_Products PRIMARY KEY,
    Code                 varchar(20)   NOT NULL,
    ProductName          nvarchar(100) NOT NULL,
    TargetWeightGrams    decimal(10,2) NOT NULL,
    PackagingSize        nvarchar(20)  NOT NULL,
    NominalRatePerMinute decimal(10,2) NOT NULL
);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_produzione_linea_fine')
CREATE NONCLUSTERED INDEX IX_produzione_linea_fine ON dbo.produzione (numero_linea, tempo_fine)
    INCLUDE (ID_produzione, progressivo, tempo_inizio, codice_articolo, peso_netto_impostato, totale_confezioni, confezioni_sotto_toll,
             confezioni_ok, confezioni_sopra_toll, confezioni_indeterminate, media_totale, espulsi_metal);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_lotto_ora_fine')
CREATE NONCLUSTERED INDEX IX_lotto_ora_fine ON dbo.lotto (ora_fine) INCLUDE (ID_produzione, dimensione, media_effettiva);

/* Where the copy stands. Ready = 0: the first copy is not finished. */
IF OBJECT_ID('dbo.CopyInfo', 'U') IS NULL
CREATE TABLE dbo.CopyInfo (
    Id            int      NOT NULL CONSTRAINT PK_CopyInfo PRIMARY KEY CHECK (Id = 1),
    Ready         bit      NOT NULL,
    CopiedAt      datetime NULL,
    FullCompareAt datetime NULL
);
IF NOT EXISTS (SELECT 1 FROM dbo.CopyInfo) INSERT INTO dbo.CopyInfo (Id, Ready) VALUES (1, 0);

/* Each comparison with stats: days compared, days found different (and
   copied again), days kept although stats no longer has them. */
IF OBJECT_ID('dbo.CopyChecks', 'U') IS NULL
CREATE TABLE dbo.CopyChecks (
    Id          bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_CopyChecks PRIMARY KEY,
    At          datetime       NOT NULL,
    FromDay     datetime       NOT NULL,
    Days        int            NOT NULL,
    SourceRows  bigint         NOT NULL,
    Differences int            NOT NULL,
    KeptDays    int            NOT NULL,
    Detail      nvarchar(2000) NOT NULL
);
