using System.Globalization;
using System.Text.Json;
using Full_Metal_Paintball_Carmagnola.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Full_Metal_Paintball_Carmagnola.Services;

// Match-scoped opt-in via append-only audit events. No profile names or phone numbers
// are retained; callbacks identify representatives by ID and are reauthorized server-side.
public static class TelegramGroupContacts
{
    // Called only after a successful, informed confirmation in the same transaction.
    // A previous explicit off choice must never be overridden by a later quantity change.
    public static async Task EnableOnConfirmationAsync(TesseramentoDbContext db,Guid match,long user,CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO telegram_community.audit_log(match_id,actor_telegram_id,event_type)
            SELECT {match},{user},'group_contact_on'
            WHERE EXISTS(SELECT 1 FROM telegram_community.participants p
                JOIN telegram_community.matches m ON m.id=p.match_id
                JOIN telegram_community.users u ON u.telegram_user_id=p.telegram_user_id
                WHERE p.match_id={match} AND p.telegram_user_id={user}
                AND p.state IN ('active','waiting') AND NOT u.blocked
                AND m.status IN ('forming','pending_staff') AND NOT m.booking_review_required)
            AND NOT EXISTS(SELECT 1 FROM telegram_community.audit_log
                WHERE match_id={match} AND actor_telegram_id={user}
                AND event_type IN ('group_contact_on','group_contact_off'))
            """,ct);
    }

    // Persist an explicit refusal even when the group is waiting, so a later
    // quantity change or automatic promotion cannot re-enable sharing.
    public static async Task DisableOnConfirmationAsync(TesseramentoDbContext db,Guid match,long user,CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714620023)",ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO telegram_community.audit_log(match_id,actor_telegram_id,event_type)
            SELECT {match},{user},'group_contact_off'
            WHERE EXISTS(SELECT 1 FROM telegram_community.participants p
                JOIN telegram_community.matches m ON m.id=p.match_id
                JOIN telegram_community.users u ON u.telegram_user_id=p.telegram_user_id
                WHERE p.match_id={match} AND p.telegram_user_id={user}
                AND p.state IN ('active','waiting') AND NOT u.blocked
                AND m.status IN ('forming','pending_staff') AND NOT m.booking_review_required)
            AND COALESCE((SELECT event_type FROM telegram_community.audit_log
                WHERE match_id={match} AND actor_telegram_id={user}
                AND event_type IN ('group_contact_on','group_contact_off')
                ORDER BY id DESC LIMIT 1),'')<>'group_contact_off'
            """,ct);
    }

    private sealed record Representative(long Id,int Quantity,bool Organizer,bool OptedIn);
    public static async Task<(string Text,List<TelegramWizardButton[]> Rows)> RenderAsync(
        TesseramentoDbContext db,TelegramWizardInput input,TimeProvider clock,CancellationToken ct)
    {
        List<TelegramWizardButton[]> rows=[];
        if(input.Revision is not Guid match || match==Guid.Empty)return ("Partita non trovata.",rows);
        string Button(string action,string value="")=>$"j:{match:N}:{action}:{value}";
        rows.Add([new("Torna alla partita",Button("v"))]);
        var conn=(NpgsqlConnection)db.Database.GetDbConnection();
        var tx=(NpgsqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
        NpgsqlCommand Command(string sql)
        {
            var cmd=new NpgsqlCommand(sql,conn,tx);
            cmd.Parameters.AddWithValue("m",match);
            cmd.Parameters.AddWithValue("u",input.UserId);
            cmd.Parameters.AddWithValue("now",clock.GetUtcNow());
            return cmd;
        }
        // Same lock order as participation and moderation. No remote calls inside transaction.
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714620023)",ct);
        DateTimeOffset start;
        int duration;
        string category;
        long organizer;
        await using(var cmd=Command("""
            SELECT starts_at,duration_minutes,category,organizer_id
            FROM telegram_community.matches m
            WHERE id=@m AND starts_at>@now AND status IN ('forming','pending_staff','confirmed')
            AND NOT booking_review_required
            AND NOT EXISTS(SELECT 1 FROM telegram_community.users WHERE telegram_user_id=@u AND blocked)
            FOR UPDATE
            """))
        await using(var reader=await cmd.ExecuteReaderAsync(ct))
        {
            if(!await reader.ReadAsync(ct))return ("Coordinamento non disponibile per questa partita.",rows);
            start=new(reader.GetDateTime(0));duration=reader.GetInt32(1);category=reader.GetString(2);organizer=reader.GetInt64(3);
        }
        List<Representative> reps=[];
        await using(var cmd=Command("""
            SELECT p.telegram_user_id,p.quantity,p.telegram_user_id=m.organizer_id,
                COALESCE((SELECT a.event_type='group_contact_on'
                    FROM telegram_community.audit_log a
                    WHERE a.match_id=p.match_id AND a.actor_telegram_id=p.telegram_user_id
                    AND a.event_type IN ('group_contact_on','group_contact_off')
                    ORDER BY a.id DESC LIMIT 1),false)
            FROM telegram_community.participants p
            JOIN telegram_community.matches m ON m.id=p.match_id
            JOIN telegram_community.users u ON u.telegram_user_id=p.telegram_user_id
            WHERE p.match_id=@m AND p.state='active' AND NOT u.blocked
            ORDER BY (p.telegram_user_id=m.organizer_id) DESC,p.created_at,p.telegram_user_id
            LIMIT 16
            """))
        await using(var reader=await cmd.ExecuteReaderAsync(ct))
            while(await reader.ReadAsync(ct))reps.Add(new(reader.GetInt64(0),reader.GetInt32(1),reader.GetBoolean(2),reader.GetBoolean(3)));
        var me=reps.SingleOrDefault(p=>p.Id==input.UserId);
        string notice="";
        var action=input.Action;
        if(action is "join_on" or "join_off")
        {
            if(me==null)return ("Solo i referenti con posti assegnati possono attivare il contatto.",rows);
            bool enabled=action=="join_on";
            if(me.OptedIn!=enabled)
            {
                var evt=enabled?"group_contact_on":"group_contact_off";
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO telegram_community.audit_log(match_id,actor_telegram_id,event_type)
                    VALUES ({match},{input.UserId},{evt})
                    """,ct);
                reps[reps.IndexOf(me)]=me=me with {OptedIn=enabled};
            }
            notice=enabled?"Contatto diretto autorizzato per questa partita.":"Contatto diretto disattivato. I contatti già condivisi non possono essere ritirati.";
        }
        if(action is "join_request")
        {
            if(!long.TryParse(input.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var targetId) || targetId==input.UserId)
                return ("Referente non valido.",rows);
            var target=reps.SingleOrDefault(p=>p.Id==targetId);
            if(me==null || target==null)return ("La richiesta è riservata ai referenti attivi della stessa partita.",rows);
            // The request button explicitly authorizes sharing the requester's ID privately.
            var payload=JsonSerializer.Serialize(new{ text="💬 Un altro referente della tua partita "+category+" — "+TelegramPresentation.When(start,duration)+" vuole organizzarsi con te. Puoi contattarlo se vuoi. Caparra e conferma spettano allo staff.",
                reply_markup=new{inline_keyboard=new[]{new[]{new{text="Contatta il referente",url="tg://user?id="+input.UserId.ToString(CultureInfo.InvariantCulture)}}}}});
            var key=$"group-contact:{match:N}:{input.UserId}:{targetId}";
            var inserted=await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO telegram_community.notifications(id,match_id,chat_id,dedupe_key,kind,payload)
                VALUES ({Guid.NewGuid()},{match},{targetId},{key},'wizard_reply',CAST({payload} AS jsonb))
                ON CONFLICT(dedupe_key) DO NOTHING
                """,ct);
            notice=inserted==1?"Richiesta privata accodata. Il referente può decidere se scriverti.":"Hai già inviato una richiesta a questo referente.";
        }
        var text="🤝 Referenti dei gruppi\n"+category+" — "+TelegramPresentation.When(start,duration)+"\n";
        if(me==null)
        {
            var host=reps.SingleOrDefault(p=>p.Id==organizer && p.OptedIn);
            if(host!=null)rows.Insert(0,[new("💬 Contatta organizzatore",null,"tg://user?id="+host.Id.ToString(CultureInfo.InvariantCulture))]);
            text+="Prima di aderire puoi contattare l'organizzatore soltanto se ha autorizzato il contatto. Gli altri referenti sono visibili dopo l'adesione.";
            return (text,rows);
        }
        text+="Coordina ritrovo, trasporto e organizzazione con gli altri gruppi. Nessun numero di telefono viene pubblicato.\n";
        int number=0;
        foreach(var rep in reps)
        {
            number++;
            var label=rep.Organizer?"Organizzatore":$"Gruppo {number}";
            text+=$"\n{label} · {rep.Quantity} giocatori"+(rep.Id==input.UserId?" (tuo gruppo)":rep.OptedIn?" · contatto diretto":" · richiesta privata");
            if(rep.Id==input.UserId)continue;
            if(rep.OptedIn)rows.Insert(rows.Count-1,[new("💬 "+label,null,"tg://user?id="+rep.Id.ToString(CultureInfo.InvariantCulture))]);
            else rows.Insert(rows.Count-1,[new("Chiedi contatto a "+label+" (condividi ID)",Button("request",rep.Id.ToString(CultureInfo.InvariantCulture)))]);
        }
        rows.Insert(0,[new(me.OptedIn?"🔒 Disattiva contatto diretto":"✅ Autorizza contatto diretto (condividi ID)",Button(me.OptedIn?"off":"on"))]);
        text+="\n\nAutorizzando il contatto diretto rendi disponibile il tuo ID Telegram ai referenti attivi della partita; se sei l'organizzatore, anche ai membri della Community interessati. Puoi disattivarlo qui. I link dipendono dalle impostazioni di privacy Telegram.";
        if(notice!="")text=notice+"\n\n"+text;
        return (text,rows);
    }
}
