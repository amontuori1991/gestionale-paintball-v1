using Full_Metal_Paintball_Carmagnola.Models;
using Microsoft.EntityFrameworkCore;

namespace Full_Metal_Paintball_Carmagnola.Services;

public sealed class TelegramPrivacyService(TesseramentoDbContext db,TimeProvider clock)
{
    public const string Notice="Community Full Metal Paintball Carmagnola — informazioni sui dati.\n"+
        "Il bot usa il tuo ID Telegram, le proposte, le adesioni e gli eventi tecnici necessari per organizzare le partite e prevenire abusi. "+
        "Non richiede nome, telefono, documenti o dati di pagamento. Confermando una nuova proposta o adesione dopo l'avviso nella chat, rendi disponibile il tuo contatto Telegram ai referenti attivi della stessa partita; per l'organizzatore anche ai membri della Community interessati a quella partita. Puoi disattivare la disponibilità in Referenti dei gruppi senza rinunciare alla partita. I contatti già condivisi non possono essere ritirati. Se chiedi un contatto privato, il tuo ID viene condiviso solo con il referente destinatario; se autorizzi il contatto staff, il tuo ID è disponibile nel gruppo riservato allo staff per quella partita. Il contatto dipende dalle impostazioni di privacy Telegram. Nessun contatto personale viene pubblicato nella Community. Le prenotazioni e i tesseramenti sono gestiti separatamente dallo staff. "+
        "Nel gruppo possono essere visibili categoria, orari, formula e numero di partecipanti. Telegram gestisce i propri servizi secondo le proprie condizioni.\n"+
        "Per informazioni sul trattamento, accesso o cancellazione dei dati e per esercitare i tuoi diritti, contatta ASD Full Metal Paintball Carmagnola tramite il sito www.paintballcarmagnola.com. "+
        "Le richieste sono valutate dallo staff tenendo conto delle adesioni ancora aperte e degli obblighi di conservazione. Non inviare documenti o dati sensibili al bot.";
    // Bounded cleanup of transient content only. Historical participation, audit and dedupe
    // are intentionally preserved pending the controller's approved retention schedule.
    public async Task<int> PruneAsync(CancellationToken ct=default)
    {
        var cutoff=clock.GetUtcNow().AddDays(-30);
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH due AS (
                SELECT id FROM telegram_community.notifications
                WHERE state IN ('sent','failed') AND created_at<{cutoff} AND payload<>jsonb_build_object()
                ORDER BY created_at,id LIMIT 100 FOR UPDATE SKIP LOCKED
            )
            UPDATE telegram_community.notifications n SET payload=jsonb_build_object()
            FROM due WHERE n.id=due.id
            """,ct);
    }
    // Explicit, bounded retention run. Keep audit rows for active matches and
    // blocked users. Never delete a match while delivery is pending or uncertain.
    public async Task<int> PruneHistoryAsync(CancellationToken ct=default)
    {
        var now=clock.GetUtcNow();
        var d30=now.AddDays(-30);
        var d90=now.AddDays(-90);
        var d180=now.AddDays(-180);
        var y1=now.AddMonths(-12);
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        // Skip rather than delay interactive participation.
        var locked=await db.Database.SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock(714620023) AS \"Value\"").SingleAsync(ct);
        if(!locked)return 0;
        var count=await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM telegram_community.proposal_drafts WHERE telegram_user_id IN
            (SELECT telegram_user_id FROM telegram_community.proposal_drafts
             WHERE updated_at<{d30} AND step NOT IN ('published')
             ORDER BY updated_at LIMIT 100 FOR UPDATE SKIP LOCKED)
            """,ct);
        // Audit has a longer retention than the match. Detach the reference only
        // after terminal match removal becomes eligible. Keep the audit event.
        var ids=await db.Database.SqlQuery<Guid>($"""
            SELECT m.id AS "Value" FROM telegram_community.matches m
            WHERE m.status IN ('completed','expired','cancelled','conflict')
            AND NOT m.booking_review_required
            AND m.starts_at+make_interval(mins=>m.duration_minutes)<{d90}
            AND m.updated_at<{d90}
            AND NOT EXISTS(SELECT 1 FROM telegram_community.notifications n
                WHERE n.match_id=m.id AND n.state IN ('pending','sending'))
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
