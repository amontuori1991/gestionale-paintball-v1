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
public sealed record TelegramWizardButton(string text, string callback_data);

public sealed class TelegramPrivateWizard(TesseramentoDbContext db, TelegramProposalService proposals,
    TelegramAvailabilityService availability, ITelegramMembership membership, TimeProvider clock)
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
            if(raw is not ("/start" or "/crea" or "/start@FullMetalPaintballBot")) return false;
            input=new(update,user,null,"start",null,null); return true;
        }
        if(raw==null||Encoding.UTF8.GetByteCount(raw)>64) return false;
        var parts=raw.Split(':',4);
        if(parts.Length!=4||parts[0]!="p"||!Guid.TryParseExact(parts[1],"N",out var revision)) return false;
        var action=parts[2] switch {"c"=>"category","f"=>"formula","d"=>"date","s"=>"slot","q"=>"quantity","y"=>"publish","x"=>"cancel","n"=>"page","r"=>"resume",_=>null};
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
        var member=await membership.IsMemberAsync(input.UserId,settings,ct);
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        var inserted=await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO telegram_community.processed_updates(update_id) VALUES ({input.UpdateId})
            ON CONFLICT DO NOTHING
            """,ct);
        if(inserted==0) { await tx.CommitAsync(ct); return TelegramIngressResult.Duplicate; }

        string message;
        List<TelegramWizardButton[]> rows=[];
        if(!member) message="Per creare una partita devi essere membro della Community Full Metal Paintball.";
        else
        {
            var action=input.Action=="page"?"resume":input.Action;
            var result=await proposals.ApplyAsync(input.UserId,input.Revision,action,input.Value,settings.CommunityChatId,ct,true);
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
                var screen=await RenderAsync(d,input.Action=="page"&&input.Revision==d.Revision?input.Value:null,ct);
                message=string.IsNullOrEmpty(message)?screen.Text:message+"\n\n"+screen.Text;
                rows=screen.Rows;
            }
            if(string.IsNullOrEmpty(message)) message="Invia /start per creare o riprendere una proposta.";
        }
        var payload=JsonSerializer.Serialize(new{ text=message, reply_markup=new{inline_keyboard=rows}, callback_query_id=input.CallbackId });
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO telegram_community.notifications(id,chat_id,dedupe_key,kind,payload)
            VALUES ({Guid.NewGuid()},{input.UserId},{"wizard:"+input.UpdateId},'wizard_reply',CAST({payload} AS jsonb))
            ON CONFLICT (dedupe_key) DO NOTHING
            """,ct);
        await tx.CommitAsync(ct);
        return TelegramIngressResult.Recorded;
    }

    private async Task<(string Text,List<TelegramWizardButton[]> Rows)> RenderAsync(TelegramProposalDraft d,string? page,CancellationToken ct)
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
                foreach(var slot in await availability.GetProposalSlotsAsync(d.LocalDate!.Value,d.Category!,d.PricingCode!,ct))
                    Add(TimeZoneInfo.ConvertTime(slot.StartsAt,TelegramAvailabilityService.RomeZone).ToString("HH:mm"),"s",slot.StartsAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
                if(rows.Count==0) text="Non ci sono più orari disponibili. Annulla e ricomincia.";
                break;
            case "quantity":
                text="Quanti giocatori porti in totale, incluso te se giochi?";
                for(int q=1;q<=16;q+=4) rows.Add(Enumerable.Range(q,4).Select(n=>new TelegramWizardButton(n.ToString(),Callback(d.Revision,"q",n.ToString()))).ToArray());
                break;
            case "review":
                var local=TimeZoneInfo.ConvertTime(d.StartsAt!.Value,TelegramAvailabilityService.RomeZone);
                text=$"Riepilogo proposta\nCategoria: {d.Category}\nFormula: {d.PricingCode}\nQuando: {local.ToString("dddd dd/MM/yyyy HH:mm",Italian)}\nDurata: {d.DurationMinutes} minuti\nPrezzo: {d.PricePerPlayer:0.00} € a persona\nGiocatori: {d.Quantity}/16\nNon è una prenotazione. La conferma spetta allo staff.";
                Add("Conferma proposta","y"); break;
            case "published":
                return ("Proposta registrata. Per crearne un'altra invia /start.",rows);
            default:
                return ("Bozza annullata. Invia /start per ricominciare.",rows);
        }
        Add("Annulla bozza","x");
        return (text,rows);
    }
}
