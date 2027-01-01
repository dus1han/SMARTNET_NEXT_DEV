-- ---------------------------------------------------------------------------
-- Issued cheques can be marked realized or returned: adds cheques.cheque_status and cheques.realized_on.
-- ---------------------------------------------------------------------------
-- Run as root via sudo, ON THE SERVER (see apply-proforma-invoices.sql for why it is manual):
--
--     scp infra/sql/apply-cheque-realization.sql deploy@<host>:~/
--     ssh deploy@<host>
--     sudo mysql smartnet_invsys < ~/apply-cheque-realization.sql
--
-- Migration 20270101110753_Phase10ChequeRealization. Requires apply-yearly-numbering.sql first.
--
-- SAFE TO RUN AHEAD OF THE RELEASE, and must be: the running version ignores both columns, but the new
-- version reads them on every cheque screen and report. No grant is needed, as no table is added.
--
-- Old cheques: nobody recorded whether they were paid. Those due before 1 December 2026 are ASSUMED realized,
-- so "not realized" does not open with years of settled cheques in it. realized_on stays NULL for them, which
-- the screens show as "date not recorded". Later ones stay Issued for somebody to confirm. Nothing is posted
-- to the ledger: payments before this release took the money out of Bank when the cheque was written.

START TRANSACTION;
ALTER TABLE `cheques` ADD `cheque_status` varchar(16) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'Issued';
ALTER TABLE `cheques` ADD `realized_on` date NULL;

-- duedate is the legacy varchar, written for every cheque, old and new. Only a real yyyy-mm-dd counts.
UPDATE `cheques`
SET `cheque_status` = 'Realized'
WHERE `deleted_at` IS NULL
  AND `duedate` REGEXP '^20[0-9]{2}-[0-9]{2}-[0-9]{2}$'
  AND `duedate` < '2026-12-01';

INSERT INTO `__EFMigrationsHistory` (`MigrationId`, `ProductVersion`)
VALUES ('20270101110753_Phase10ChequeRealization', '9.0.0');

COMMIT;

SELECT `data_origin`, `cheque_status`, COUNT(*), MIN(`duedate`), MAX(`duedate`)
FROM `cheques` WHERE `deleted_at` IS NULL GROUP BY `data_origin`, `cheque_status`;
