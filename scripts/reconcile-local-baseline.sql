-- Verified against the complete 20261206143630_Inital schema.
-- The old local schema differs only in these two sim_categories columns.
\set ON_ERROR_STOP on
BEGIN;
DO $$
BEGIN
    IF current_database() <> 'trustsim_db' THEN
        RAISE EXCEPTION 'This repair is for the local Docker trustsim_db database.';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM "__EFMigrationsHistory" WHERE migration_id = '20261202151730_Inital') THEN
        RAISE EXCEPTION 'Expected original migration history is missing. Compare the schema before applying this repair.';
    END IF;
END $$;
ALTER TABLE sim_categories ADD COLUMN IF NOT EXISTS pattern_regex varchar(500);
ALTER TABLE sim_categories ADD COLUMN IF NOT EXISTS match_scope varchar(30) NOT NULL DEFAULT 'ANY_BLOCK';
INSERT INTO "__EFMigrationsHistory" (migration_id, product_version)
VALUES ('20261206143630_Inital', '8.0.34')
ON CONFLICT (migration_id) DO NOTHING;
COMMIT;
