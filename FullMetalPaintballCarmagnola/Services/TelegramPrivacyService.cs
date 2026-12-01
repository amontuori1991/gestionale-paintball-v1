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
}
