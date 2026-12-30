-- Dopo 20261229_WA1.sql e prima dell'attivazione. Nessun aggiornamento dello storico.
BEGIN;
ALTER TABLE wa1_event ADD COLUMN IF NOT EXISTS operation_id uuid;
ALTER TABLE wa1_event ADD COLUMN IF NOT EXISTS included text[];
COMMIT;
