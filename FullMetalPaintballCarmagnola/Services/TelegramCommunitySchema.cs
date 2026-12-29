using Full_Metal_Paintball_Carmagnola.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Full_Metal_Paintball_Carmagnola.Services;

// Explicit initialization only, never on a normal web startup.
public static class TelegramCommunitySchema
{
    public const int CurrentVersion=1;

    public static async Task EnsureAsync(TesseramentoDbContext db, CancellationToken cancellationToken = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714620021)", cancellationToken);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE SCHEMA IF NOT EXISTS telegram_community;
            CREATE TABLE IF NOT EXISTS telegram_community.schema_version (
                singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
                version integer NOT NULL CHECK (version>0),
                installed_at timestamptz NOT NULL DEFAULT now()
            );
            """, cancellationToken);
        var conn=(NpgsqlConnection)db.Database.GetDbConnection();
        await using(var check=new NpgsqlCommand("SELECT version FROM telegram_community.schema_version WHERE singleton",conn,
            (NpgsqlTransaction)Microsoft.EntityFrameworkCore.Storage.DbContextTransactionExtensions.GetDbTransaction(tx)))
        {
            var existing=await check.ExecuteScalarAsync(cancellationToken);
            if(existing is int version && version!=CurrentVersion)
                throw new InvalidOperationException("Unsupported Telegram schema version.");
        }
        await db.Database.ExecuteSqlRawAsync(Sql, cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO telegram_community.schema_version(singleton,version) VALUES (true,{CurrentVersion})
            ON CONFLICT(singleton) DO NOTHING
            """,cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    // Read-only gate. Never initialize schema as a side effect of an HTTP request.
    public static async Task<bool> IsAvailableAsync(TesseramentoDbContext db,CancellationToken ct=default)
        => (await CheckAsync(db,null,ct)).Available;

    // Fold scheduling hints into the existing version read. Requests and legacy
    // passes still check just the version. An empty queue needs no direct session.
    internal static async Task<(bool Available,bool Work,bool Maintenance)> CheckAsync(
        TesseramentoDbContext db,DateTimeOffset? until,CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var conn=(NpgsqlConnection)db.Database.GetDbConnection();
            await using var check=new Npgsql.NpgsqlCommand("""
                SELECT to_regclass('telegram_community.users') IS NOT NULL
                   AND to_regclass('telegram_community.matches') IS NOT NULL
                   AND to_regclass('telegram_community.participants') IS NOT NULL
                   AND to_regclass('telegram_community.notifications') IS NOT NULL
                   AND to_regclass('telegram_community.audit_log') IS NOT NULL
                   AND to_regclass('telegram_community.proposal_drafts') IS NOT NULL
                   AND to_regclass('telegram_community.processed_updates') IS NOT NULL
                   AND to_regclass('telegram_community.delivery_control') IS NOT NULL
                   AND to_regclass('telegram_community.schema_version') IS NOT NULL
                   AND EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema='telegram_community' AND table_name='matches' AND column_name='booking_review_required')
                   AND EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema='telegram_community' AND table_name='audit_log' AND column_name='staff_actor')
                   AND EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema='telegram_community' AND table_name='participants' AND column_name='revision')
                   AND EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema='telegram_community' AND table_name='matches' AND column_name='booking_checked_at')
                """,conn);
            if(!(bool)(await check.ExecuteScalarAsync(ct))!)return default;
            const string schedule = """
                SELECT version,
                    EXISTS(SELECT 1 FROM telegram_community.notifications WHERE state IN ('pending','sending')),
                    EXISTS(SELECT 1 FROM telegram_community.matches WHERE status='confirmed'
                        OR (status IN ('forming','pending_staff') AND
                            (starts_at<=@until OR (active_count<8 AND deadline_at<=@until))))
                FROM telegram_community.schema_version WHERE singleton
                """;
            await using var version=new NpgsqlCommand(until.HasValue ? schedule :
                "SELECT version FROM telegram_community.schema_version WHERE singleton",conn);
            if(until.HasValue)version.Parameters.AddWithValue("until",until.Value);
            await using var reader=await version.ExecuteReaderAsync(ct);
            if(!await reader.ReadAsync(ct) || reader.GetInt32(0)!=CurrentVersion)return default;
            return (true,!until.HasValue || reader.GetBoolean(1),until.HasValue && reader.GetBoolean(2));
        }
        finally{await db.Database.CloseConnectionAsync();}
    }

    private const string Sql = """
        CREATE TABLE IF NOT EXISTS telegram_community.users (
            telegram_user_id bigint PRIMARY KEY CHECK (telegram_user_id > 0),
            created_at timestamptz NOT NULL DEFAULT now(),
            blocked boolean NOT NULL DEFAULT false
        );

        CREATE TABLE IF NOT EXISTS telegram_community.matches (
            id uuid PRIMARY KEY,
            organizer_id bigint NOT NULL REFERENCES telegram_community.users(telegram_user_id),
            category text NOT NULL CHECK (category IN ('Adulti', 'Kids')),
            pricing_code text NOT NULL CHECK (length(pricing_code) BETWEEN 1 AND 100),
            listino_id smallint NOT NULL CHECK (listino_id > 0),
            price_per_player numeric(10,2) NOT NULL CHECK (price_per_player >= 0),
            starts_at timestamptz NOT NULL,
            duration_minutes integer NOT NULL CHECK (duration_minutes >= 60),
            deadline_at timestamptz NOT NULL,
            capacity integer NOT NULL DEFAULT 16 CHECK (capacity >= 8),
            active_count integer NOT NULL DEFAULT 0,
            status text NOT NULL DEFAULT 'forming' CHECK
                (status IN ('forming','pending_staff','confirmed','expired','cancelled','completed','conflict')),
            booking_id integer UNIQUE,
            community_message_id bigint,
            created_at timestamptz NOT NULL DEFAULT now(),
            updated_at timestamptz NOT NULL DEFAULT now(),
            CHECK (extract(isodow FROM starts_at AT TIME ZONE 'Europe/Rome') IN (6,7)),
            CHECK (deadline_at = starts_at - interval '24 hours'),
            CHECK (active_count BETWEEN 0 AND capacity),
            CHECK (status NOT IN ('confirmed','completed') OR booking_id IS NOT NULL),
            CHECK (booking_id IS NULL OR status IN ('confirmed','completed','cancelled'))
        );

        ALTER TABLE telegram_community.matches ADD COLUMN IF NOT EXISTS booking_review_required boolean NOT NULL DEFAULT false;
        ALTER TABLE telegram_community.matches ADD COLUMN IF NOT EXISTS booking_checked_at timestamptz;
        CREATE INDEX IF NOT EXISTS matches_status_start_idx
            ON telegram_community.matches(status, starts_at);
        CREATE INDEX IF NOT EXISTS matches_deadline_idx
            ON telegram_community.matches(deadline_at) WHERE status = 'forming';

        -- One row per organizer/representative and match, including waiting and withdrawn.
        CREATE TABLE IF NOT EXISTS telegram_community.participants (
            match_id uuid NOT NULL REFERENCES telegram_community.matches(id) ON DELETE RESTRICT,
            telegram_user_id bigint NOT NULL REFERENCES telegram_community.users(telegram_user_id),
            quantity integer NOT NULL CHECK (quantity BETWEEN 1 AND 16),
            state text NOT NULL CHECK (state IN ('active','waiting','withdrawn')),
            created_at timestamptz NOT NULL DEFAULT now(),
            updated_at timestamptz NOT NULL DEFAULT now(),
            PRIMARY KEY (match_id, telegram_user_id)
        );
        ALTER TABLE telegram_community.participants ADD COLUMN IF NOT EXISTS revision bigint NOT NULL DEFAULT 1;
        CREATE OR REPLACE FUNCTION telegram_community.bump_participant_revision()
        RETURNS trigger LANGUAGE plpgsql AS $revision$
        BEGIN
            IF NEW.state IS DISTINCT FROM OLD.state OR NEW.quantity IS DISTINCT FROM OLD.quantity THEN
                NEW.revision := OLD.revision + 1;
            ELSE
                NEW.revision := OLD.revision;
            END IF;
            RETURN NEW;
        END;
        $revision$;
        DROP TRIGGER IF EXISTS participants_revision ON telegram_community.participants;
        CREATE TRIGGER participants_revision BEFORE UPDATE ON telegram_community.participants
            FOR EACH ROW EXECUTE FUNCTION telegram_community.bump_participant_revision();

        CREATE INDEX IF NOT EXISTS participants_queue_idx
            ON telegram_community.participants(match_id, state, created_at, telegram_user_id);

        -- Atomic parent-row update serializes competing capacity changes.
        -- The parent CHECK rejects an overflow and rolls back the entire statement.
        CREATE OR REPLACE FUNCTION telegram_community.sync_active_count()
        RETURNS trigger LANGUAGE plpgsql AS $body$
        DECLARE
            delta integer := 0;
            target_id uuid;
        BEGIN
            IF TG_OP = 'UPDATE' THEN
                IF NEW.match_id <> OLD.match_id OR NEW.telegram_user_id <> OLD.telegram_user_id THEN
                    RAISE EXCEPTION 'Participant identity is immutable' USING ERRCODE = '23514';
                END IF;
            END IF;
            IF TG_OP <> 'INSERT' THEN
                target_id := OLD.match_id;
                IF OLD.state = 'active' THEN delta := delta - OLD.quantity; END IF;
            END IF;
            IF TG_OP <> 'DELETE' THEN
                target_id := NEW.match_id;
                IF NEW.state = 'active' THEN delta := delta + NEW.quantity; END IF;
            END IF;
            IF delta <> 0 THEN
                UPDATE telegram_community.matches
                SET active_count = active_count + delta, updated_at = now()
                WHERE id = target_id;
                IF NOT FOUND THEN RAISE EXCEPTION 'Missing community match'; END IF;
            END IF;
            RETURN NULL;
        END;
        $body$;

        DROP TRIGGER IF EXISTS participants_sync_count ON telegram_community.participants;
        CREATE TRIGGER participants_sync_count
            AFTER INSERT OR UPDATE OR DELETE ON telegram_community.participants
            FOR EACH ROW EXECUTE FUNCTION telegram_community.sync_active_count();

        CREATE TABLE IF NOT EXISTS telegram_community.processed_updates (
            update_id bigint PRIMARY KEY CHECK (update_id >= 0),
            processed_at timestamptz NOT NULL DEFAULT now()
        );

        CREATE TABLE IF NOT EXISTS telegram_community.notifications (
            id uuid PRIMARY KEY,
            match_id uuid REFERENCES telegram_community.matches(id),
            chat_id bigint NOT NULL CHECK (chat_id <> 0),
            dedupe_key text NOT NULL UNIQUE,
            kind text NOT NULL,
            payload jsonb NOT NULL,
            state text NOT NULL DEFAULT 'pending' CHECK (state IN ('pending','sending','sent','failed')),
            attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
            next_attempt_at timestamptz NOT NULL DEFAULT now(),
            lease_until timestamptz,
            sent_at timestamptz,
            telegram_message_id bigint,
            created_at timestamptz NOT NULL DEFAULT now()
        );
        CREATE TABLE IF NOT EXISTS telegram_community.delivery_control (
            singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
            paused_until timestamptz NOT NULL DEFAULT '-infinity',
            updated_at timestamptz NOT NULL DEFAULT now()
        );
        INSERT INTO telegram_community.delivery_control(singleton) VALUES (true) ON CONFLICT DO NOTHING;
        CREATE INDEX IF NOT EXISTS notifications_due_idx
            ON telegram_community.notifications(state, next_attempt_at);

        CREATE TABLE IF NOT EXISTS telegram_community.audit_log (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            match_id uuid REFERENCES telegram_community.matches(id),
            actor_telegram_id bigint REFERENCES telegram_community.users(telegram_user_id),
            event_type text NOT NULL,
            created_at timestamptz NOT NULL DEFAULT now()
        );
        ALTER TABLE telegram_community.audit_log ADD COLUMN IF NOT EXISTS staff_actor text;
        -- TG05: one persistent wizard per Telegram user.
        CREATE TABLE IF NOT EXISTS telegram_community.proposal_drafts (
            telegram_user_id bigint PRIMARY KEY REFERENCES telegram_community.users(telegram_user_id),
            revision uuid NOT NULL,
            step text NOT NULL CHECK (step IN ('category','formula','date','slot','quantity','review','published','cancelled')),
            category text CHECK (category IN ('Adulti','Kids')),
            pricing_code text,
            listino_id smallint,
            price_per_player numeric(10,2),
            duration_minutes integer,
            local_date date,
            starts_at timestamptz,
            quantity integer CHECK (quantity BETWEEN 1 AND 16),
            published_match_id uuid UNIQUE REFERENCES telegram_community.matches(id),
            updated_at timestamptz NOT NULL DEFAULT now(),
            CHECK (step <> 'published' OR published_match_id IS NOT NULL)
        );
        CREATE INDEX IF NOT EXISTS audit_match_idx
            ON telegram_community.audit_log(match_id, created_at);
        """;
}
