/*
  RIC2, 09/12/2026: from 11:09 the collector recorded the production with a 10 g target
  (article 10G) while the packs weighed ~505 g (recipe nominal read as 10). This moves those
  rows to the 500 g target: produzione rows and their lotto rows under the 500G id.

  Run on CDS-CTRLCHKWR, in database stats, AFTER the corrected ricciarelli_collector.ps1
  is deployed (it switches the running production to 500G itself). Safe to run again:
  it only touches rows still under the 10G id.

    sqlcmd -S .\SQLEXPRESS -E -C -d stats -i fix-2026-12-09-ric2-nominal-10g.sql
*/
SET XACT_ABORT ON;
SET NOCOUNT ON;

DECLARE @old char(43) = 'RIC2' + '0000000010G         ' + '09.12.2026-11:09:07';
DECLARE @new char(43) = 'RIC2' + '00000000500G        ' + '09.12.2026-11:09:07';

SELECT 'before' AS stage, ID_produzione, COUNT(*) AS rows_, MAX(peso_netto_impostato) AS target_g, MAX(tempo_fine) AS last_write
FROM produzione WHERE ID_produzione IN (@old, @new) GROUP BY ID_produzione;

BEGIN TRANSACTION;

-- Lots the corrected collector already rewrote under the new id: drop the old copy.
DELETE o FROM lotto o
WHERE o.ID_produzione = @old
  AND EXISTS (SELECT 1 FROM lotto n WHERE n.ID_produzione = @new AND n.progressivo_lotto = o.progressivo_lotto);

-- The others move to the new id, with the legal TU1 of 500 g (485 g instead of 9.1 g).
UPDATE lotto SET ID_produzione = @new, soglia_TU1 = 485.0 WHERE ID_produzione = @old;

UPDATE produzione
SET ID_produzione = @new, codice_articolo = '00000000500G        ', peso_netto_impostato = 500
WHERE ID_produzione = @old;

COMMIT;

SELECT 'after' AS stage, ID_produzione, COUNT(*) AS rows_, MAX(peso_netto_impostato) AS target_g, MAX(tempo_fine) AS last_write
FROM produzione WHERE ID_produzione IN (@old, @new) GROUP BY ID_produzione;
SELECT 'lots' AS stage, COUNT(*) AS lots, MIN(soglia_TU1) AS tu1_min, MAX(soglia_TU1) AS tu1_max
FROM lotto WHERE ID_produzione = @new;
