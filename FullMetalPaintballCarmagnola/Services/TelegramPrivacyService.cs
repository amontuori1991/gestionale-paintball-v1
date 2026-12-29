using Full_Metal_Paintball_Carmagnola.Models;
using Microsoft.EntityFrameworkCore;

namespace Full_Metal_Paintball_Carmagnola.Services;

public sealed class TelegramPrivacyService(TesseramentoDbContext db,TimeProvider clock)
{
    public const string Notice="Community Full Metal Paintball Carmagnola — informazioni sui dati.\nTitolare: ASD Full Metal Paintball Carmagnola, contattabile tramite www.paintballcarmagnola.com.\n"+
        "Il bot usa il tuo ID Telegram, le proposte, le adesioni e gli eventi tecnici. Le finalità sono gestire il servizio richiesto, garantire sicurezza e prevenire abusi. La condivisione facoltativa del contatto può essere revocata senza rinunciare alla partecipazione. "+
        "Non richiede nome, telefono, documenti o dati di pagamento. Se scegli di confermare una nuova proposta o adesione con condivisione del contatto, rendi disponibile il tuo contatto Telegram ai referenti attivi della stessa partita; per l'organizzatore anche ai membri della Community interessati a quella partita. Puoi disattivare la disponibilità in Referenti dei gruppi senza rinunciare alla partita. I contatti già condivisi non possono essere ritirati. Se chiedi un contatto privato, il tuo ID viene condiviso solo con il referente destinatario; se autorizzi il contatto staff, il tuo ID è disponibile nel gruppo riservato allo staff per quella partita. Il contatto dipende dalle impostazioni di privacy Telegram. Nessun contatto personale viene pubblicato nella Community. Le prenotazioni e i tesseramenti sono gestiti separatamente dallo staff. "+
        "Nel gruppo possono essere visibili categoria, orari, formula e numero di partecipanti. Lo staff autorizzato gestisce il servizio; Render ospita l’applicazione e Neon il database. Telegram gestisce la messaggistica secondo la propria informativa (telegram.org/privacy). I dati necessari alla gestione delle proposte e delle adesioni sono richiesti per usare queste funzioni; la condivisione del contatto è facoltativa. Il bot non conferma automaticamente prenotazioni né decide pagamenti.\n"+
        "Per informazioni sul trattamento, accesso o cancellazione dei dati e per esercitare i tuoi diritti, contatta ASD Full Metal Paintball Carmagnola tramite il sito www.paintballcarmagnola.com. "+
        "Le richieste sono valutate dallo staff tenendo conto delle adesioni ancora aperte e degli obblighi di conservazione. Non inviare documenti o dati sensibili al bot.";
    public const string RightsNotice="Per chiedere accesso, rettifica, cancellazione, limitazione, opposizione o portabilità dei dati, quando applicabili, contatta ASD Full Metal Paintball Carmagnola attraverso www.paintballcarmagnola.com. Indica che la richiesta riguarda la Community Telegram, senza inviare documenti al bot. Lo staff verificherà la tua identità e valuterà la richiesta. Puoi revocare la condivisione dei contatti in qualsiasi momento da Referenti dei gruppi. Puoi presentare un reclamo al Garante per la protezione dei dati personali: www.garanteprivacy.it.";
    // Bounded cleanup of transient content only.
    public async Task<int> PruneAsync(CancellationToken ct=default)
    {
        var cutoff=clock.GetUtcNow().AddDays(-30);
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH due AS (
                SELECT id FROM telegram_community.notifications
                WHERE state IN ('sent','failed') AND created_at<{cutoff} AND (sent_at IS NULL OR sent_at<{cutoff}) AND payload<>jsonb_build_object()
                ORDER BY created_at,id LIMIT 100 FOR UPDATE SKIP LOCKED
            )
            UPDATE telegram_community.notifications n SET payload=jsonb_build_object()
            FROM due WHERE n.id=due.id
            """,ct);
    }
    public const string RetentionNotice="Conservazione: bozze non pubblicate 30 giorni dall'ultimo aggiornamento; contenuto delle notifiche concluse 30 giorni; partite terminali e adesioni 90 giorni dalla fine e dall'ultimo aggiornamento, salvo operazioni in corso o verifiche necessarie; audit e metadati tecnici 180 giorni, salvo dipendenze operative e moderazione; account privi di riferimenti residui dopo almeno 12 mesi senza interazioni registrate dal bot; i soli metadati delle risposte private sono conservati fino a 12 mesi per verificare l'inattività, senza il contenuto del messaggio. Gli identificativi tecnici degli aggiornamenti Telegram sono conservati per evitare duplicazioni. Gli utenti bloccati sono conservati finché necessario per prevenire abusi, con riesame dello staff. I messaggi già consegnati a Telegram non sono cancellati dalla pulizia del database. Username pubblici recuperati al momento del contatto, senza archivio dedicato. Prenotazioni e tesseramenti hanno una gestione distinta.";
    // Explicit, bounded retention run. Keep audit rows for active matches and
    // blocked users. Never delete a match while delivery is pending or sending.
    public async Task<int> PruneHistoryAsync(CancellationToken ct=default)
        => await TryPruneHistoryAsync(ct) ?? 0;

    // Distinguish an unavailable advisory lock from a completed empty scan.
    internal async Task<int?> TryPruneHistoryAsync(CancellationToken ct)
    {
        var now=clock.GetUtcNow();
        var d30=now.AddDays(-30);
        var d90=now.AddDays(-90);
        var d180=now.AddDays(-180);
        var y1=now.AddMonths(-12);
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        // Skip rather than delay interactive participation.
        var locked=await db.Database.SqlQueryRaw<bool>("SELECT pg_try_advisory_xact_lock(714620023) AS \"Value\"").ToListAsync(ct);
        if(locked.Count!=1 || !locked[0])return null;
        var count=await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM telegram_community.proposal_drafts WHERE telegram_user_id IN
            (SELECT telegram_user_id FROM telegram_community.proposal_drafts
             WHERE updated_at<{d30} AND step NOT IN ('published') AND published_match_id IS NULL
             ORDER BY updated_at LIMIT 100 FOR UPDATE SKIP LOCKED)
            """,ct);
        // Audit has a longer retention than the match. Detach the reference only
        // after terminal match removal becomes eligible. Keep the audit event.
        var ids=await db.Database.SqlQuery<Guid>($"""
            SELECT m.id AS "Value" FROM telegram_community.matches m
            WHERE m.status IN ('completed','expired','cancelled','conflict')
            AND NOT m.booking_review_required
            AND NOT EXISTS(SELECT 1 FROM telegram_community.participants p WHERE p.match_id=m.id AND p.updated_at>={d90})
            AND m.starts_at+make_interval(mins=>m.duration_minutes)<{d90}
            AND m.updated_at<{d90}
            AND NOT EXISTS(SELECT 1 FROM telegram_community.notifications n
                WHERE n.match_id=m.id AND (n.state IN ('pending','sending') OR n.created_at>={d30} OR n.sent_at>={d30}))
            ORDER BY m.starts_at LIMIT 25 FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct);
        foreach(var id in ids)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM telegram_community.proposal_drafts WHERE published_match_id={id}",ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM telegram_community.notifications WHERE match_id={id}",ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE telegram_community.audit_log SET match_id=NULL WHERE match_id={id}",ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM telegram_community.participants WHERE match_id={id}",ct);
            count+=await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM telegram_community.matches WHERE id={id}",ct);
        }
        count+=await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM telegram_community.audit_log WHERE id IN
            (SELECT a.id FROM telegram_community.audit_log a
             WHERE a.match_id IS NULL AND a.created_at<{d180}
             AND NOT EXISTS(SELECT 1 FROM telegram_community.users u WHERE u.telegram_user_id=a.actor_telegram_id AND u.blocked)
             ORDER BY a.created_at LIMIT 100 FOR UPDATE SKIP LOCKED)
            """,ct);
        count+=await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM telegram_community.notifications WHERE id IN
            (SELECT id FROM telegram_community.notifications WHERE match_id IS NULL
             AND state IN ('sent','failed') AND created_at<{d180}
             AND (sent_at IS NULL OR sent_at<{d180})
             AND (chat_id<0 OR NOT EXISTS(SELECT 1 FROM telegram_community.users u WHERE u.telegram_user_id=notifications.chat_id) OR (created_at<{y1} AND (sent_at IS NULL OR sent_at<{y1})))
             ORDER BY created_at LIMIT 100 FOR UPDATE SKIP LOCKED)
            """,ct);
        count+=await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM telegram_community.users WHERE telegram_user_id IN
            (SELECT u.telegram_user_id FROM telegram_community.users u
             WHERE NOT u.blocked AND u.created_at<{y1}
             AND NOT EXISTS(SELECT 1 FROM telegram_community.matches m WHERE m.organizer_id=u.telegram_user_id)
             AND NOT EXISTS(SELECT 1 FROM telegram_community.participants p WHERE p.telegram_user_id=u.telegram_user_id)
             AND NOT EXISTS(SELECT 1 FROM telegram_community.proposal_drafts d WHERE d.telegram_user_id=u.telegram_user_id)
             AND NOT EXISTS(SELECT 1 FROM telegram_community.audit_log a WHERE a.actor_telegram_id=u.telegram_user_id)
             AND NOT EXISTS(SELECT 1 FROM telegram_community.notifications n WHERE n.chat_id=u.telegram_user_id)
             ORDER BY u.created_at LIMIT 100 FOR UPDATE SKIP LOCKED)
            """,ct);
        // processed_updates deliberately retained as replay protection, pending a
        // separately validated stale-update rejection policy.
        await tx.CommitAsync(ct);
        return count;
    }
}
