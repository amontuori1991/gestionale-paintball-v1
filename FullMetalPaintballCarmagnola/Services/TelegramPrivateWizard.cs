using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Full_Metal_Paintball_Carmagnola.Models;
using Microsoft.EntityFrameworkCore;

namespace Full_Metal_Paintball_Carmagnola.Services;

public interface ITelegramMembership
{
    Task<bool> IsMemberAsync(long userId, TelegramWebhookSettings settings, CancellationToken ct);
}

public sealed class TelegramMembership(HttpClient http) : ITelegramMembership
{
    public async Task<bool> IsMemberAsync(long userId, TelegramWebhookSettings settings, CancellationToken ct)
    {
        // Token must never be logged. HttpClient logging is disabled for this named client.
        if (string.IsNullOrWhiteSpace(settings.BotToken) ||
            !System.Text.RegularExpressions.Regex.IsMatch(settings.BotToken, @"^[0-9]+:[A-Za-z0-9_-]+$"))
            throw new InvalidOperationException("Telegram membership configuration unavailable.");
        try
        {
            using var response = await http.PostAsJsonAsync(
                "https://api.telegram.org/bot" + settings.BotToken + "/getChatMember",
                new { chat_id = settings.CommunityChatId, user_id = userId }, ct);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException("Telegram membership lookup failed.");
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = json.RootElement;
            if (!root.GetProperty("ok").GetBoolean()) throw new InvalidOperationException("Telegram membership lookup failed.");
            var result = root.GetProperty("result");
            return result.GetProperty("status").GetString() switch
            {
                "creator" or "administrator" or "member" => true,
                "restricted" => result.TryGetProperty("is_member", out var member) && member.ValueKind == JsonValueKind.True,
                _ => false
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException or TaskCanceledException)
        {
            // Do not propagate request URI or token in exception logs.
            throw new InvalidOperationException("Telegram membership lookup unavailable.");
        }
    }
}

public sealed record TelegramWizardInput(long UpdateId, long UserId, Guid? Revision, string Action, string? Value, string? CallbackId);
public sealed record TelegramWizardButton(string text, [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? callback_data, [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? url=null);

public sealed class TelegramPrivateWizard(TesseramentoDbContext db, TelegramProposalService proposals,
    TelegramAvailabilityService availability, ITelegramMembership membership, TimeProvider clock, TelegramParticipationService? participation=null)
{
    private static readonly CultureInfo Italian = CultureInfo.GetCultureInfo("it-IT");
    public static bool TryParse(JsonElement root, out TelegramWizardInput? input)
    {
        input = null;
        static bool P(JsonElement x,string n,out JsonElement v) { v=default; return x.ValueKind==JsonValueKind.Object && x.TryGetProperty(n,out v); }
        static bool L(JsonElement x,string n,out long v) { v=0; return P(x,n,out var e)&&e.ValueKind==JsonValueKind.Number&&e.TryGetInt64(out v); }
        static string? S(JsonElement x,string n)=>P(x,n,out var e)&&e.ValueKind==JsonValueKind.String?e.GetString():null;
        if(!L(root,"update_id",out var update)||update<0) return false;
        JsonElement message,sender;
        string? callback=null,raw;
        bool isCallback=P(root,"callback_query",out var query);
        if(isCallback)
        {
            if(!P(query,"message",out message)||!P(query,"from",out sender)) return false;
            callback=S(query,"id"); raw=S(query,"data");
            if(string.IsNullOrEmpty(callback)||callback.Length>128) return false;
        }
        else
        {
            if(!P(root,"message",out message)||!P(message,"from",out sender)||P(message,"sender_chat",out _)) return false;
            raw=S(message,"text");
        }
        if(!L(sender,"id",out var user)||user<=0||!P(sender,"is_bot",out var bot)||bot.ValueKind!=JsonValueKind.False||
            !P(message,"chat",out var chat)||S(chat,"type")!="private"||!L(chat,"id",out var chatId)||chatId!=user) return false;
        if(!isCallback)
        {
            if(raw!=null && raw.StartsWith("/start match_",StringComparison.Ordinal) && Guid.TryParseExact(raw[13..],"N",out var directMatch))
            { input=new(update,user,directMatch,"join_v","",null); return true; }
            if(raw is not ("/start" or "/crea" or "/start@FullMetalPaintballBot" or "/partite" or "/miepartite" or "/start partite" or "/privacy" or "/cancelladati")) return false;
            input=new(update,user,null,raw is "/partite" or "/start partite"?"browse":raw=="/miepartite"?"mine":raw=="/cancelladati"?"privacy_rights":raw=="/privacy"?"privacy":raw=="/crea"?"start":"menu",null,null); return true;
        }
        if(raw==null||Encoding.UTF8.GetByteCount(raw)>64) return false;
        if(raw is "menu:create" or "menu:home" or "menu:help" or "menu:privacy" or "menu:retention" or "menu:rights") { input=new(update,user,null,raw switch {"menu:create"=>"start","menu:help"=>"help","menu:privacy"=>"privacy","menu:retention"=>"privacy_retention","menu:rights"=>"privacy_rights",_=>"menu"},null,callback); return true; }
        var parts=raw.Split(':',4);
        if(parts.Length==4 && parts[0]=="j" && Guid.TryParseExact(parts[1],"N",out var match) && parts[2] is "v" or "q" or "x" or "b" or "m" or "r" or "s" or "groups" or "on" or "off" or "request" or "qa" or "qn" or "choose")
        {
            input=new(update,user,match,"join_"+parts[2],parts[3],callback); return true;
        }
        if(parts.Length!=4||parts[0]!="p"||!Guid.TryParseExact(parts[1],"N",out var revision)) return false;
        var action=parts[2] switch {"c"=>"category","f"=>"formula","d"=>"date","s"=>"slot","q"=>"quantity","y"=>"publish","ya"=>"publish_contact","x"=>"cancel","n"=>"page","r"=>"resume",_=>null};
        if(action==null) return false;
        input=new(update,user,revision,action,parts[3],callback); return true;
    }

    public static string Callback(Guid revision,string action,string value="")
    {
        var data=$"p:{revision:N}:{action}:{value}";
        if(Encoding.UTF8.GetByteCount(data)>64) throw new InvalidOperationException("Callback exceeds Telegram limit.");
        return data;
    }

    public async Task<TelegramIngressResult> HandleAsync(TelegramWizardInput input, TelegramWebhookSettings settings, CancellationToken ct)
    {
        if(!settings.IsReady) return TelegramIngressResult.Ignored;
        // External membership check before holding DB locks; failures return non-success for Telegram retry.
        var privateInfo=input.Action is "privacy" or "privacy_retention" or "privacy_rights";
        var member=privateInfo || await membership.IsMemberAsync(input.UserId,settings,ct);
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        var inserted=await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO telegram_community.processed_updates(update_id) VALUES ({input.UpdateId})
            ON CONFLICT DO NOTHING
            """,ct);
        if(inserted==0) { await tx.CommitAsync(ct); return TelegramIngressResult.Duplicate; }

        string message;
        List<TelegramWizardButton[]> rows=[];
        if(privateInfo)
        {
            message=input.Action switch {"privacy_retention"=>TelegramPrivacyService.RetentionNotice,"privacy_rights"=>TelegramPrivacyService.RightsNotice,_=>TelegramPrivacyService.Notice};
            rows.Add([new("Tempi di conservazione","menu:retention")]);
            rows.Add([new("Richiedi cancellazione / esercita i tuoi diritti","menu:rights")]);
            rows.Add([new("Contatta ASD tramite il sito",null,"https://www.paintballcarmagnola.com")]);
            if(input.Action!="privacy")rows.Add([new("Informativa Privacy","menu:privacy")]);
        }
        else if(!member)
        {
            message="👋 Benvenuto! Per partecipare entra prima nella Community Full Metal Paintball, poi verifica l'iscrizione.";
            if(settings.SafeInviteUrl is string invite) rows.Add([new("👥 Entra nella Community",null,invite)]);
            else message+="\nChiedi il link di invito allo staff.";
            rows.Add([new("✅ Sono entrato, continua",input.Action=="join_v" && input.Revision.HasValue?"j:"+input.Revision.Value.ToString("N")+":v:":"menu:home")]);
        }
        else if(input.Action is "menu" or "help")
        {
            var blocked=await db.Database.SqlQuery<long>($"SELECT count(*) AS \"Value\" FROM telegram_community.users WHERE telegram_user_id={input.UserId} AND blocked").SingleAsync(ct);
            if(blocked>0) message="Accesso non disponibile. Contatta lo staff.";
            else
            {
                message="🎯 Benvenuto nella Full Metal Paintball Community!\nOrganizza una partita o unisciti ad altri giocatori.\n1. Scegli una proposta o creane una.\n2. Indica quanti giocatori porti.\n3. Con almeno 8 giocatori lo staff organizza caparra e conferma. Massimo 16.\nLe proposte sotto soglia scadono 24 ore prima. Nessuna prenotazione è automatica. Per Kids il referente deve essere maggiorenne.";
                rows.Add([new("➕ Organizza una partita","menu:create")]);
                rows.Add([new("🔎 Trova una partita","j:"+Guid.Empty.ToString("N")+":b:0")]);
                rows.Add([new("👥 Le mie partite","j:"+Guid.Empty.ToString("N")+":m:0")]);
                rows.Add([new("ℹ️ Come funziona","menu:help"),new("🔒 Privacy","menu:privacy")]);
            }
        }
        else if(input.Action is "browse" or "mine" || input.Action.StartsWith("join_",StringComparison.Ordinal))
        {
            (message,rows)=await RenderParticipationAsync(input,settings,ct);
        }
        else
        {
            var action=input.Action switch {"page"=>"resume","publish_contact"=>"publish",_=>input.Action};
            var result=await proposals.ApplyAsync(input.UserId,input.Revision,action,input.Value,settings.CommunityChatId,ct,true,settings.StaffChatId,input.Action=="publish_contact");
            var d=result.Draft;
            message=result.Code switch
            {
                "blocked"=>"Accesso non disponibile. Contatta lo staff.",
                "published"=>"Proposta salvata e accodata per la pubblicazione. Il campo NON è ancora prenotato.",
                "stale"=>"Questo pulsante non è più attuale. Riprendi dalla schermata aggiornata.",
                "recheck_required"=>"Prezzo o disponibilità cambiati: seleziona nuovamente.",
                "duplicate_proposal"=>"Hai già una proposta attiva per questa formula e orario.",
                "unavailable"=>"Fascia non disponibile. Seleziona un'altra opzione o annulla.",
                _=>""
            };
            if(d!=null && result.Code!="blocked")
            {
                var screen=await RenderAsync(d,input.Action=="page"&&input.Revision==d.Revision?input.Value:null,ct,result.Slots);
                message=string.IsNullOrEmpty(message)?screen.Text:message+"\n\n"+screen.Text;
                rows=screen.Rows;
                if(d.PublishedMatchId is Guid published && d.Step=="published") { message+="\nPer concordare caparra e conferma puoi autorizzare lo staff a contattarti su Telegram (condivisione del tuo ID nel gruppo riservato)."; rows.Add([new("Autorizza contatto Staff","j:"+published.ToString("N")+":s:")]); rows.Add([new("🤝 Referenti dei gruppi","j:"+published.ToString("N")+":groups:")]); }
            }
            if(string.IsNullOrEmpty(message)) message="Invia /crea per creare o riprendere una proposta.";
            if(input.Action=="start")message+="\n\nInformazioni sul trattamento dei dati: /privacy.";
            if(result.Code!="blocked") { rows.Add([new("Partite disponibili","j:"+Guid.Empty.ToString("N")+":b:0")]); rows.Add([new("Le mie partite","j:"+Guid.Empty.ToString("N")+":m:0")]); }
        }
        if(!rows.Any(row=>row.Any(button=>button.callback_data=="menu:home"))) rows.Add([new("Menu principale","menu:home")]);
        var payload=JsonSerializer.Serialize(new{ text=message, reply_markup=new{inline_keyboard=rows}, callback_query_id=input.CallbackId });
        // A transaction can start first but wait behind a later participation change.
        // Mark first eligibility at enqueue, after serialization. Keep created_at for retention.
        bool participationReply=input.Action is "join_q" or "join_qa" or "join_qn" or "join_x";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO telegram_community.notifications(id,chat_id,dedupe_key,kind,payload,next_attempt_at)
            VALUES ({Guid.NewGuid()},{input.UserId},{"wizard:"+input.UpdateId},{(privateInfo?"privacy_reply":"wizard_reply")},CAST({payload} AS jsonb),
                CASE WHEN {participationReply} THEN statement_timestamp() ELSE now() END)
            ON CONFLICT (dedupe_key) DO NOTHING
            """,ct);
        await tx.CommitAsync(ct);
        return TelegramIngressResult.Recorded;
    }

    private async Task<(string Text,List<TelegramWizardButton[]> Rows)> RenderParticipationAsync(TelegramWizardInput input,TelegramWebhookSettings settings,CancellationToken ct)
    {
        List<TelegramWizardButton[]> rows=[];
        var conn=(NpgsqlConnection)db.Database.GetDbConnection();
        var tx=(NpgsqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
        NpgsqlCommand Command(string sql)
        {
            var cmd=new NpgsqlCommand(sql,conn,tx);
            cmd.Parameters.AddWithValue("u",input.UserId);
            cmd.Parameters.AddWithValue("now",clock.GetUtcNow());
            cmd.Parameters.AddWithValue("m",input.Revision??Guid.Empty);
            return cmd;
        }
        string Button(Guid id,string action,string value="")=>$"j:{id:N}:{action}:{value}";
        await using(var guard=Command("SELECT EXISTS(SELECT 1 FROM telegram_community.users WHERE telegram_user_id=@u AND blocked)"))
            if((bool)(await guard.ExecuteScalarAsync(ct))!) return ("Accesso non disponibile.",rows);
        var action=input.Action;
        if(action is "join_groups" or "join_on" or "join_off" or "join_request")
            return await TelegramGroupContacts.RenderAsync(db,input,clock,ct);
        string notice="";
        if(action is "join_r" or "join_s")
        {
            if(input.Revision==null || input.Revision==Guid.Empty) return ("Proposta non trovata.",rows);
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714620023)",ct);
            long organizer;
            bool participant;
            await using(var contact=Command("""
                SELECT m.organizer_id, EXISTS(SELECT 1 FROM telegram_community.participants p WHERE p.match_id=m.id AND p.telegram_user_id=@u AND p.state='active')
                FROM telegram_community.matches m JOIN telegram_community.users u ON u.telegram_user_id=m.organizer_id
                WHERE m.id=@m AND m.starts_at>@now AND m.status IN ('forming','pending_staff','confirmed') AND NOT u.blocked AND NOT EXISTS(SELECT 1 FROM telegram_community.users a WHERE a.telegram_user_id=@u AND a.blocked)
                FOR UPDATE OF m
                """))
            await using(var reader=await contact.ExecuteReaderAsync(ct))
            {
                if(!await reader.ReadAsync(ct))return ("Contatto non disponibile.",rows);
                organizer=reader.GetInt64(0);participant=reader.GetBoolean(1);
            }
            if(action=="join_r")
            {
                if(!participant || organizer==input.UserId) return ("Il contatto è riservato ai referenti dei gruppi aderenti.",rows);
                var contactPayload=JsonSerializer.Serialize(new{ text="Un referente aderente alla tua partita "+input.Revision.Value.ToString("N")[..8]+" desidera coordinarsi con te. Ha autorizzato il contatto su Telegram. Se vuoi, contattalo; non condividere dati di pagamento nel gruppo. Se il collegamento non funziona, chiedi assistenza allo staff.",
                    reply_markup=new{inline_keyboard=new[]{new[]{new{text="Contatta il partecipante",url="tg://user?id="+input.UserId.ToString(CultureInfo.InvariantCulture)}}}}});
                var key=$"contact:{input.Revision.Value:N}:{input.UserId}";
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO telegram_community.notifications(id,match_id,chat_id,dedupe_key,kind,payload)
                    VALUES ({Guid.NewGuid()},{input.Revision.Value},{organizer},{key},'wizard_reply',CAST({contactPayload} AS jsonb))
                    ON CONFLICT(dedupe_key) DO NOTHING
                    """,ct);
                notice="Richiesta di contatto registrata. L'organizzatore può decidere se scriverti. Una richiesta per partita; in alternativa contatta lo staff.";
            }
            else
            {
                if(organizer!=input.UserId)return ("Solo l'organizzatore può autorizzare il contatto.",rows);
                var key=$"staff-contact:{input.Revision.Value:N}";
                var staffPayload=JsonSerializer.Serialize(new{matchId=input.Revision.Value});
                var inserted=await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO telegram_community.notifications(id,match_id,chat_id,dedupe_key,kind,payload)
                    VALUES ({Guid.NewGuid()},{input.Revision.Value},{settings.StaffChatId},{key},'threshold_changed',CAST({staffPayload} AS jsonb))
                    ON CONFLICT(dedupe_key) DO NOTHING
                    """,ct);
                notice=inserted==1?"Hai autorizzato lo staff a contattarti su Telegram per questa partita.":"Autorizzazione già registrata.";
            }
            action="join_v";
        }
        if(action=="join_choose")
        {
            if(input.Revision is not Guid choice || choice==Guid.Empty)return ("Proposta non trovata.",rows);
            var fields=(input.Value??"").Split(',');
            if(fields.Length!=2 || !long.TryParse(fields[0],NumberStyles.None,CultureInfo.InvariantCulture,out var expected) || expected<0 || !int.TryParse(fields[1],out var n) || n is <1 or >16)return ("Quantità non valida.",rows);
            rows.Add([new("Conferma e condividi contatto",Button(choice,"qa",input.Value!))]);
            rows.Add([new("Conferma senza condividere",Button(choice,"qn",input.Value!))]);
            rows.Add([new("Indietro",Button(choice,"v"))]);
            return ($"Confermi {n} giocatori? Puoi rendere disponibile il tuo contatto Telegram agli altri referenti attivi, oppure aderire senza condividerlo. Una preferenza già disattivata resta tale fino alla riattivazione esplicita.",rows);
        }
        if(action is "join_q" or "join_qa" or "join_qn" or "join_x")
        {
            if(participation==null || input.Revision==null) return ("Funzione non disponibile.",rows);
            int? quantity=null;
            var fields=(input.Value??"").Split(',');
            long expected;
            if(fields.Length!=2 || !long.TryParse(fields[0],NumberStyles.None,CultureInfo.InvariantCulture,out expected) || expected<0)
                return ("Pulsante non più valido. Apri /partite o /miepartite.",rows);
            if(action is "join_q" or "join_qa" or "join_qn")
            {
                if(!int.TryParse(fields[1],out var n)||n is <1 or >16) return ("Quantità non valida.",rows);
                quantity=n;
            }
            else if(fields[1]!="0") return ("Pulsante non valido.",rows);
            var result=await participation.ApplyAsync(input.UserId,input.Revision.Value,quantity,settings.CommunityChatId,settings.StaffChatId,ct,true,expected);
            if(action=="join_qa" && (result.Code is "active" or "waiting"))
                await TelegramGroupContacts.EnableOnConfirmationAsync(db,input.Revision.Value,input.UserId,ct);
            if(action=="join_qn" && (result.Code is "active" or "waiting" or "unchanged"))
                await TelegramGroupContacts.DisableOnConfirmationAsync(db,input.Revision.Value,input.UserId,ct);
            notice=result.Code switch
            {
                "active"=>"Adesione registrata.", "waiting"=>"Gruppo in lista d'attesa.", "withdrawn"=>"Rinuncia registrata.",
                "stale"=>"Questo pulsante è superato. Usa la schermata aggiornata.", "unchanged"=>"Nessuna modifica.", "overlap"=>"Hai già una partecipazione in un orario sovrapposto.",
                "increase_unavailable"=>"Non ci sono posti per aumentare il gruppo; mantieni i posti già assegnati.",
                "deadline"=>"Termine adesioni raggiunto.", "closed"=>"Modifica non consentita. Contatta lo staff.",
                _=>"Operazione non disponibile."
            };
            action="join_v";
        }
        if(action is "browse" or "mine" or "join_b" or "join_m")
        {
            var mine=action is "mine" or "join_m";
            var page=int.TryParse(input.Value,out var parsed)?Math.Clamp(parsed,0,100):0;
            var sql=mine?"""
                SELECT m.id,m.category,m.starts_at,m.active_count,m.capacity,m.booking_review_required
                FROM telegram_community.matches m JOIN telegram_community.participants p ON p.match_id=m.id
                WHERE p.telegram_user_id=@u AND p.state IN ('active','waiting') AND m.starts_at>@now
                AND m.status IN ('forming','pending_staff','confirmed')
                ORDER BY m.starts_at,m.id LIMIT 9 OFFSET @offset
                """:"""
                SELECT m.id,m.category,m.starts_at,m.active_count,m.capacity,m.booking_review_required
                FROM telegram_community.matches m
                WHERE m.status IN ('forming','pending_staff') AND m.deadline_at>@now
                ORDER BY m.starts_at,m.id LIMIT 9 OFFSET @offset
                """;
            await using var cmd=Command(sql);cmd.Parameters.AddWithValue("offset",page*8);
            await using var r=await cmd.ExecuteReaderAsync(ct);
            int n=0;bool more=false;
            while(await r.ReadAsync(ct))
            {
                if(n++==8){more=true;break;}
                var when=TimeZoneInfo.ConvertTime(new DateTimeOffset(r.GetDateTime(2)),TelegramAvailabilityService.RomeZone);
                rows.Add([new($"{r.GetString(1)} {when:dd/MM HH:mm} — {r.GetInt32(3)}/{(r.GetInt32(3)<8?8:r.GetInt32(4))}{(r.GetBoolean(5)?" · Verifica staff":"")}",Button(r.GetGuid(0),"v"))]);
            }
            var nav=mine?"m":"b";
            if(page>0)rows.Add([new("◀ Precedenti",Button(Guid.Empty,nav,(page-1).ToString()))]);
            if(more&&page<100)rows.Add([new("Successivi ▶",Button(Guid.Empty,nav,(page+1).ToString()))]);
            rows.Add([new("Menu principale","menu:home")]);
            return (n==0?"Nessuna partita disponibile.":mine?"Le tue partite":"Proposte disponibili — non sono prenotazioni confermate.",rows);
        }
        await using(var cmd=Command("""
            SELECT m.category,m.pricing_code,m.starts_at,m.duration_minutes,m.price_per_player,m.active_count,m.capacity,CASE WHEN m.status='confirmed' AND m.booking_review_required THEN 'review' ELSE m.status END,m.deadline_at,
                COALESCE(p.state,''),COALESCE(p.quantity,0),COALESCE(p.revision,0),
                (SELECT COALESCE(sum(quantity),0)::int FROM telegram_community.participants w WHERE w.match_id=m.id AND w.state='waiting'),m.organizer_id
            FROM telegram_community.matches m LEFT JOIN telegram_community.participants p ON p.match_id=m.id AND p.telegram_user_id=@u
            WHERE m.id=@m
            """))
        await using(var r=await cmd.ExecuteReaderAsync(ct))
        {
            if(!await r.ReadAsync(ct))return ("Proposta non trovata.",rows);
            var when=TimeZoneInfo.ConvertTime(new DateTimeOffset(r.GetDateTime(2)),TelegramAvailabilityService.RomeZone);
            var status=r.GetString(7);var state=r.GetString(9);var quantity=r.GetInt32(10);var version=r.GetInt64(11).ToString(CultureInfo.InvariantCulture);
            var label=status switch {"forming"=>"In formazione","pending_staff"=>"In attesa staff","confirmed"=>"Confermata","expired"=>"Scaduta","cancelled"=>"Annullata","review"=>"Conferma sospesa: contatta lo staff","completed"=>"Conclusa",_=>status};
            var text=$"🎯 {r.GetString(0)} — {TelegramPresentation.Formula(r.GetString(1))}\n📅 {TelegramPresentation.When(new DateTimeOffset(r.GetDateTime(2)),r.GetInt32(3))}\n💶 {TelegramPresentation.Price(r.GetDecimal(4))}\n{TelegramPresentation.Players(r.GetInt32(5),r.GetInt32(6),r.GetInt32(12))}\n{label}";
            if(status=="review")text="La prenotazione è stata modificata. Orario e condizioni precedenti non sono confermati. Contatta lo staff.";
            if(state is "active" or "waiting")text+=$"\nIl tuo gruppo: {quantity} ({(state=="active"?"aderente":"lista d'attesa")})";
            var id=input.Revision!.Value;
            if(status is "forming" or "pending_staff")
            {
                if(clock.GetUtcNow()<new DateTimeOffset(r.GetDateTime(8)))
                {
                    text+="\n⏰ Adesioni entro "+TelegramPresentation.Deadline(new DateTimeOffset(r.GetDateTime(8)))+".\nScegli il numero TOTALE dei tuoi giocatori. Potrai scegliere se condividere il tuo contatto prima di confermare.";
                    for(int i=1;i<=16;i+=4)rows.Add(Enumerable.Range(i,4).Select(n=>new TelegramWizardButton(n.ToString(),Button(id,"choose",version+","+n.ToString(CultureInfo.InvariantCulture)))).ToArray());
                }
                if((state is "active" or "waiting")&&clock.GetUtcNow()<new DateTimeOffset(r.GetDateTime(2)))rows.Add([new("Rinuncia al gruppo",Button(id,"x",version+",0"))]);
            }
            if((status is "forming" or "pending_staff" or "confirmed") && clock.GetUtcNow()<new DateTimeOffset(r.GetDateTime(2)))
            {
                rows.Add([new("🤝 Referenti dei gruppi",Button(id,"groups"))]);
                if(r.GetInt64(13)==input.UserId)
                    rows.Add([new("Autorizza Staff (condividi ID)",Button(id,"s"))]);
                else if(state=="active")
                    rows.Add([new("Chiedi contatto (condividi il tuo ID)",Button(id,"r"))]);
            }
            rows.Add([new("Torna alle partite",Button(Guid.Empty,"b","0"))]);
            rows.Add([new("Menu principale","menu:home")]);
            return (string.IsNullOrEmpty(notice)?text:notice+"\n\n"+text,rows);
        }
    }

    private async Task<(string Text,List<TelegramWizardButton[]> Rows)> RenderAsync(TelegramProposalDraft d,string? page,CancellationToken ct,IReadOnlyList<TelegramAvailableSlot>? slots=null)
    {
        List<TelegramWizardButton[]> rows=[];
        void Add(string label,string action,string value="")=>rows.Add([new(label,Callback(d.Revision,action,value))]);
        string text;
        switch(d.Step)
        {
            case "category":
                text="Crea una partita: scegli la categoria. Per Kids il referente deve essere maggiorenne.";
                Add("Adulti","c","Adulti"); Add("Kids","c","Kids"); break;
            case "formula":
                text="Scegli la formula dal listino attuale.";
                foreach(var f in await availability.GetFormulasAsync(d.Category!,ct))
                    if(!f.RequiresStaff) Add($"{f.Label} – {f.PricePerPlayer.ToString("0.00",Italian)} €","f",f.Code);
                break;
            case "date":
                text="Scegli un sabato o una domenica. Gli orari saranno verificati dopo la scelta.";
                var today=DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(),TelegramAvailabilityService.RomeZone).DateTime);
                var days=Enumerable.Range(0,today.AddMonths(6).DayNumber-today.DayNumber+1)
                    .Select(today.AddDays).Where(TelegramAvailabilityService.IsWeekend).ToArray();
                var maxPage=Math.Max(0,(days.Length-1)/8);
                var index=int.TryParse(page,out var i)?Math.Clamp(i,0,maxPage):0;
                foreach(var day in days.Skip(index*8).Take(8)) Add(day.ToString("ddd dd MMM yyyy",Italian),"d",day.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture));
                if(index>0) Add("◀ Precedenti","n",(index-1).ToString(CultureInfo.InvariantCulture));
                if(index<maxPage) Add("Successivi ▶","n",(index+1).ToString(CultureInfo.InvariantCulture));
                break;
            case "slot":
                text="Scegli un orario disponibile.";
                foreach(var slot in slots ?? await availability.GetProposalSlotsAsync(d.LocalDate!.Value,d.Category!,d.PricingCode!,ct))
                    Add(TimeZoneInfo.ConvertTime(slot.StartsAt,TelegramAvailabilityService.RomeZone).ToString("HH:mm"),"s",slot.StartsAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
                if(rows.Count==0) text="Non ci sono più orari disponibili. Annulla e ricomincia.";
                break;
            case "quantity":
                text="Quanti giocatori porti in totale, incluso te se giochi?";
                for(int q=1;q<=16;q+=4) rows.Add(Enumerable.Range(q,4).Select(n=>new TelegramWizardButton(n.ToString(),Callback(d.Revision,"q",n.ToString()))).ToArray());
                break;
            case "review":
                var local=TimeZoneInfo.ConvertTime(d.StartsAt!.Value,TelegramAvailabilityService.RomeZone);
                text=$"Riepilogo proposta\nCategoria: {d.Category}\nFormula: {TelegramPresentation.Formula(d.PricingCode)}\nQuando: {local.ToString("dddd dd/MM/yyyy HH:mm",Italian)}\nDurata: {d.DurationMinutes} minuti\nPrezzo: {d.PricePerPlayer:0.00} € a persona\n{TelegramPresentation.Players(d.Quantity!.Value,16)}\nAdesioni entro {TelegramPresentation.Deadline(d.StartsAt.Value.AddHours(-24))}.\nNon è una prenotazione. Caparra e conferma spettano allo staff.";
                text+="\nConfermando rendi disponibile il tuo contatto Telegram ai referenti attivi e ai membri della Community interessati a questa partita. Puoi disattivarlo da Referenti dei gruppi.";
                Add("Conferma proposta e condividi contatto","ya"); Add("Conferma senza condividere","y"); break;
            case "published":
                return ("Proposta registrata. Per crearne un'altra invia /crea.",rows);
            default:
                return ("Bozza annullata. Invia /crea per ricominciare.",rows);
        }
        Add("Annulla bozza","x");
        return (text,rows);
    }
}
