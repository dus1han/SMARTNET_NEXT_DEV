-- ---------------------------------------------------------------------------
-- Document numbering can restart at 1 every year: adds document_series.yearly_from (nullable) and the
-- per-year counters, document_series_years.
-- ---------------------------------------------------------------------------
-- Run as root via sudo, ON THE SERVER (see apply-proforma-invoices.sql for why it is manual):
--
--     scp infra/sql/apply-yearly-numbering.sql deploy@<host>:~/
--     ssh deploy@<host>
--     sudo mysql smartnet_invsys < ~/apply-yearly-numbering.sql
--
-- Migration 20270101094801_Phase10YearlyNumbering. Requires apply-stock-receipt-cost.sql first.
--
-- SAFE TO RUN AHEAD OF THE RELEASE, and must be: the running version ignores both, but the new version
-- reads yearly_from every time it numbers a document, so without it NOTHING can be saved.
--
-- Changes no numbering by itself. Each series keeps its running counter until somebody ticks
-- "Restart at 1 every year" in Settings > Numbering.

START TRANSACTION;
ALTER TABLE `document_series` ADD `yearly_from` int NULL;

CREATE TABLE `document_series_years` (
    `series_id` bigint NOT NULL,
    `year` int NOT NULL,
    `next_number` bigint NOT NULL,
    CONSTRAINT `PK_document_series_years` PRIMARY KEY (`series_id`, `year`),
    CONSTRAINT `FK_document_series_years_document_series_series_id` FOREIGN KEY (`series_id`) REFERENCES `document_series` (`id`) ON DELETE CASCADE
) CHARACTER SET=utf8mb4;

INSERT INTO `__EFMigrationsHistory` (`MigrationId`, `ProductVersion`)
VALUES ('20270101094801_Phase10YearlyNumbering', '9.0.0');

COMMIT;

-- The app user holds UPDATE/DELETE per table (see narrow-app-user-grants.sh), so a new table needs its
-- own grant. Without it the year's FIRST document saves and the second fails: "UPDATE command denied".
GRANT UPDATE, DELETE ON `smartnet_invsys`.`document_series_years` TO 'smartnet_invsys_next'@'%';
FLUSH PRIVILEGES;

-- Should show yearly_from (Null = YES), the new table, and every series with its prefix.
SHOW COLUMNS FROM `document_series` WHERE Field = 'yearly_from';
SHOW TABLES LIKE 'document_series_years';
SELECT company_id, doc_type, prefix, next_number, padding, yearly_from FROM document_series ORDER BY company_id, doc_type;
