-- Manuale. Non viene eseguito dall'applicazione.
BEGIN;
CREATE TABLE IF NOT EXISTS wa1_config (
    singleton boolean PRIMARY KEY CHECK(singleton),
    last_old integer NOT NULL,
    activated timestamptz NOT NULL DEFAULT now()
);
INSERT INTO wa1_config(singleton,last_old)
SELECT true,coalesce(max("Id"),0) FROM "Partite" ON CONFLICT DO NOTHING;

CREATE TABLE IF NOT EXISTS wa1_template (
    kind text NOT NULL, lang text NOT NULL CHECK(lang IN ('ITA','ENG')),
    body text NOT NULL, revision integer NOT NULL,
    PRIMARY KEY(kind,lang)
);
CREATE TABLE IF NOT EXISTS wa1_event (
    seq bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    game integer NOT NULL REFERENCES "Partite"("Id"),
    kind text NOT NULL,
    state text NOT NULL CHECK(state IN ('sent','later','ignored','open')),
    actor text NOT NULL, recorded timestamptz NOT NULL DEFAULT clock_timestamp(),
    sent timestamptz, due timestamptz, wake timestamptz,
    lang text, revision integer, correction bigint REFERENCES wa1_event(seq),
    CHECK(due IS NULL OR (sent IS NOT NULL AND due > sent AND due <= sent + interval '36 hours')),
    CHECK((state='later')=(wake IS NOT NULL))
);
-- Ultimo esito per tipo e cronologia paginata per partita.
CREATE INDEX IF NOT EXISTS wa1_current ON wa1_event(game,kind,seq DESC);
CREATE INDEX IF NOT EXISTS wa1_history ON wa1_event(game,seq DESC);
COMMIT;
