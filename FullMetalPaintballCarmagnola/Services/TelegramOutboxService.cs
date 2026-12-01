using System.Net.Http.Json;
using System.Text.Json;
using Full_Metal_Paintball_Carmagnola.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Full_Metal_Paintball_Carmagnola.Services;

public sealed record TelegramDeliveryResult(string Outcome,long? MessageId=null,int RetrySeconds=0);
public interface ITelegramDelivery
{
    Task<TelegramDeliveryResult> SendAsync(TelegramWebhookSettings settings,long chat,string text,JsonElement? markup,string? callback,CancellationToken ct,long? editMessageId=null);
}
public sealed class TelegramDelivery(HttpClient http):ITelegramDelivery
{
    public async Task<TelegramDeliveryResult> SendAsync(TelegramWebhookSettings settings,long chat,string text,JsonElement? markup,string? callback,CancellationToken ct,long? editMessageId=null)
    {
        if(!settings.CanDeliver) return new("failed");
        var url="https://api.telegram.org/bot"+settings.BotToken+"/";
        // Callback acknowledgement is best effort; never retry the message solely because it failed.
        if(!string.IsNullOrEmpty(callback))
        {
            try { using var ack=await http.PostAsJsonAsync(url+"answerCallbackQuery",new{callback_query_id=callback},ct); }
            catch(Exception ex) when(ex is HttpRequestException or TaskCanceledException) { if(ct.IsCancellationRequested)throw; }
        }
        try
        {
            if(markup.HasValue) markup=await TelegramContactLinks.ResolveAsync(http,url,settings.CommunityChatId,markup.Value,ct);
            var body=new Dictionary<string,object>{{"chat_id",chat},{"text",text}};
            if(markup.HasValue)body["reply_markup"]=markup.Value;
            if(editMessageId.HasValue)
            {
                body["message_id"]=editMessageId.Value;
                if(!markup.HasValue)body["reply_markup"]=new{inline_keyboard=Array.Empty<object>()};
            }
            using var response=await http.PostAsJsonAsync(url+(editMessageId.HasValue?"editMessageText":"sendMessage"),body,ct);
            using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root=json.RootElement;
            if(response.IsSuccessStatusCode && root.TryGetProperty("ok",out var ok) && ok.ValueKind==JsonValueKind.True)
            {
                if(root.TryGetProperty("result",out var result)&&result.TryGetProperty("message_id",out var id)&&id.TryGetInt64(out var messageId))return new("sent",messageId);
                return new("uncertain");
            }
            if(editMessageId.HasValue && (int)response.StatusCode==400 &&
                root.TryGetProperty("description",out var description) &&
                description.ValueKind==JsonValueKind.String &&
                description.GetString()!.Contains("message is not modified",StringComparison.OrdinalIgnoreCase))
                return new("sent",editMessageId);
            if((int)response.StatusCode==429)
            {
                int seconds=60;
                if(root.TryGetProperty("parameters",out var p)&&p.TryGetProperty("retry_after",out var retry)&&retry.TryGetInt32(out var n))seconds=Math.Clamp(n,1,86400);
                return new("retry",null,seconds);
            }
            // Network/5xx outcome may have been accepted: fail closed rather than duplicate.
            return new((int)response.StatusCode>=500?"uncertain":"failed");
        }
        catch(Exception ex) when(ex is HttpRequestException or JsonException or TaskCanceledException)
        {if(ct.IsCancellationRequested)throw;return new("uncertain");}
    }
}
public sealed class TelegramOutboxService(TesseramentoDbContext db,ITelegramDelivery delivery,TimeProvider clock,bool ownsContext=false, ILogger<TelegramOutboxService>? logger=null):IDisposable,IAsyncDisposable
{
    public void Dispose(){if(ownsContext)db.Dispose();}
    public async ValueTask DisposeAsync(){if(ownsContext)await db.DisposeAsync();}
    public async Task<int> DrainAsync(TelegramWebhookSettings settings,int limit=10,CancellationToken ct=default)
    {
        if(!settings.CanDeliver)return 0;
        if(limit is <1 or >50)throw new ArgumentOutOfRangeException(nameof(limit));
        // One dispatcher at a time across instances. Session lock is released in finally,
        // and no DB transaction is held during an external HTTP call.
        await db.Database.OpenConnectionAsync(ct);
        var dispatcherConnection=(NpgsqlConnection)db.Database.GetDbConnection();
        bool locked=false;
        try
        {
            await using(var lockCommand=new NpgsqlCommand("SELECT pg_try_advisory_lock(714620022)",dispatcherConnection))
                locked=(bool)(await lockCommand.ExecuteScalarAsync(ct))!;
            if(!locked)return 0;
            return await DrainLockedAsync(settings,limit,ct);
        }
        finally
        {
            try
            {
                if(locked)
                {
                    await using var unlock=new NpgsqlCommand("SELECT pg_advisory_unlock(714620022)",dispatcherConnection);
                    await unlock.ExecuteScalarAsync(CancellationToken.None);
                }
            }
            finally{await db.Database.CloseConnectionAsync();}
        }
    }

    private async Task<int> DrainLockedAsync(TelegramWebhookSettings settings,int limit,CancellationToken ct)
    {
        int processed=0;
        for(int i=0;i<limit;i++)
        {
            var now=clock.GetUtcNow();
            Guid id=Guid.Empty;Guid? match=null;long chat=0;string kind="",payload="";int attempts=0;DateTimeOffset created=now;
            bool found=false;
            await using(var tx=await db.Database.BeginTransactionAsync(ct))
            {
                var conn=(NpgsqlConnection)db.Database.GetDbConnection();
                var tr=(NpgsqlTransaction)tx.GetDbTransaction();
                await using(var pause=new NpgsqlCommand("SELECT paused_until>@now FROM telegram_community.delivery_control WHERE singleton",conn,tr))
                {
                    pause.Parameters.AddWithValue("now",now);
                    // Fail closed on missing singleton.
                    if(await pause.ExecuteScalarAsync(ct) is not bool paused || paused)return processed;
                }
                // Expired sending leases are ambiguous: no blind replay of a potentially delivered message.
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE telegram_community.notifications SET state='failed',lease_until=NULL
                    WHERE state='sending' AND lease_until<={now}
                    """,ct);
                // Permanently discard ordinary replies queued during a block, rather than delivering them on unblock.
                await db.Database.ExecuteSqlRawAsync("""
                    UPDATE telegram_community.notifications n SET state='failed',payload=jsonb_build_object(),lease_until=NULL
                    WHERE n.state='pending' AND n.chat_id>0 AND n.kind NOT IN ('privacy_reply','proposal_confirmed','booking_review_required','booking_cancelled','proposal_cancelled','proposal_expired')
                    AND EXISTS(SELECT 1 FROM telegram_community.users u WHERE u.telegram_user_id=n.chat_id AND u.blocked)
                    """,ct);
                await using(var cmd=new NpgsqlCommand("""
                    SELECT id,match_id,chat_id,kind,payload::text,attempts,created_at
                    FROM telegram_community.notifications
                    WHERE state='pending' AND next_attempt_at<=@now
                    AND (chat_id<0 OR kind IN ('privacy_reply','proposal_confirmed','booking_review_required','booking_cancelled','proposal_cancelled','proposal_expired') OR NOT EXISTS(SELECT 1 FROM telegram_community.users u WHERE u.telegram_user_id=notifications.chat_id AND u.blocked))
                    AND (match_id IS NULL OR chat_id NOT IN (@community,@staff) OR NOT EXISTS(
                        SELECT 1 FROM telegram_community.notifications prior
                        WHERE prior.match_id=notifications.match_id AND prior.chat_id=notifications.chat_id
                          AND prior.id<>notifications.id AND
                          (prior.state='sending' OR (prior.state='pending' AND (prior.created_at,prior.id)<(notifications.created_at,notifications.id)))))
                    
                    ORDER BY CASE WHEN kind IN ('wizard_reply','privacy_reply') THEN 0 ELSE 1 END,created_at,id LIMIT 1 FOR UPDATE SKIP LOCKED
                    """,conn,tr))
                {
                    cmd.Parameters.AddWithValue("now",now);
                    cmd.Parameters.AddWithValue("community",settings.CommunityChatId);
                    cmd.Parameters.AddWithValue("staff",settings.StaffChatId);
                    await using var r=await cmd.ExecuteReaderAsync(ct);
                    if(await r.ReadAsync(ct))
                    {
                    found=true;
                    id=r.GetGuid(0);match=r.IsDBNull(1)?null:r.GetGuid(1);chat=r.GetInt64(2);kind=r.GetString(3);payload=r.GetString(4);attempts=r.GetInt32(5)+1;created=new DateTimeOffset(r.GetDateTime(6));
                    }
                }
                if(!found)
                {
                    // Persist expired lease cleanup even when there is no pending notification.
                    await tx.CommitAsync(ct);
                    break;
                }
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE telegram_community.notifications SET state='sending',attempts={attempts},lease_until={now.AddMinutes(2)} WHERE id={id}
                    """,ct);
                await tx.CommitAsync(ct);
            }
            var deliveryTimer=System.Diagnostics.Stopwatch.StartNew();
            TelegramDeliveryResult result;
            try
            {
                using var json=JsonDocument.Parse(payload);
                var p=json.RootElement;
                if(chat<0&&chat!=settings.CommunityChatId&&chat!=settings.StaffChatId)result=new("failed");
                else if((kind=="wizard_reply"||kind=="privacy_reply")&&chat>0)
                {
                    var text=p.GetProperty("text").GetString()!;
                    JsonElement? markup=p.TryGetProperty("reply_markup",out var m)?m:null;
                    var callback=p.TryGetProperty("callback_query_id",out var cb)&&cb.ValueKind==JsonValueKind.String?cb.GetString():null;
                    result=await delivery.SendAsync(settings,chat,text,markup,callback,ct);
                }
                else if(match.HasValue && kind is "proposal_created" or "participation_changed" or "threshold_changed" or "proposal_expired" or "waitlist_promoted" or "proposal_confirmed" or "booking_review_required" or "booking_cancelled" or "proposal_cancelled")
                {
                    // Render current state, not a stale snapshot of participant counts.
                    string? text=null;JsonElement? markup=null;long? editId=null;
                    await db.Database.OpenConnectionAsync(ct);
                    try
                    {
                        var conn=(NpgsqlConnection)db.Database.GetDbConnection();
                        await using var cmd=new NpgsqlCommand("""
                            SELECT category,pricing_code,starts_at,duration_minutes,price_per_player,active_count,capacity,status,booking_review_required,community_message_id,deadline_at,
                                (SELECT COALESCE(sum(quantity),0)::int FROM telegram_community.participants p WHERE p.match_id=m.id AND p.state='waiting'),
                                (SELECT telegram_message_id FROM telegram_community.notifications n WHERE n.match_id=m.id AND n.chat_id=@staff AND n.state='sent' AND n.telegram_message_id IS NOT NULL ORDER BY n.created_at,n.id LIMIT 1),m.organizer_id,
                                EXISTS(SELECT 1 FROM telegram_community.notifications n WHERE n.match_id=m.id AND n.chat_id=@staff AND n.dedupe_key='staff-contact:'||replace(m.id::text,'-',''))
                            FROM telegram_community.matches m WHERE id=@m
                            """,conn);
                        cmd.Parameters.AddWithValue("m",match.Value);
                        cmd.Parameters.AddWithValue("staff",settings.StaffChatId);
                        await using var r=await cmd.ExecuteReaderAsync(ct);
                        if(await r.ReadAsync(ct))
                        {
                            if(chat==settings.CommunityChatId && !r.IsDBNull(9))editId=r.GetInt64(9);
                            if(chat==settings.StaffChatId && !r.IsDBNull(12))editId=r.GetInt64(12);
                            var status=r.GetString(7);
                            if(status=="confirmed"&&r.GetBoolean(8))status="review";
                            var label=status switch {"forming"=>"In formazione","pending_staff"=>"In attesa staff","expired"=>"Scaduta","confirmed"=>"Confermata","cancelled"=>"Annullata","review"=>"Conferma sospesa: contattare lo staff","completed"=>"Conclusa",_=>status};
                            var when=TimeZoneInfo.ConvertTime(new DateTimeOffset(r.GetDateTime(2)),TelegramAvailabilityService.RomeZone);
                            var title=kind switch {"proposal_confirmed"=>"Partita confermata dallo staff","proposal_created"=>"Nuova proposta","proposal_expired"=>"Proposta scaduta","waitlist_promoted"=>"Posti assegnati dalla lista d'attesa","threshold_changed"=>"Aggiornamento per lo staff",_=>"Aggiornamento partecipanti"};
                            if(chat==settings.CommunityChatId)title="Community Full Metal Paintball — proposta";
                            if(status=="review")title="Prenotazione modificata: verifica dello staff necessaria";
                            if(status=="cancelled")title="Proposta Community annullata";
                            if(status=="completed")title="Proposta conclusa (orario previsto terminato)";
                            if(status=="expired")title="Proposta scaduta";
                            text=$"🎯 {title}\n{r.GetString(0)} — {TelegramPresentation.Formula(r.GetString(1))}\n📅 {TelegramPresentation.When(new DateTimeOffset(r.GetDateTime(2)),r.GetInt32(3))}\n💶 {TelegramPresentation.Price(r.GetDecimal(4))}\n{TelegramPresentation.Players(r.GetInt32(5),r.GetInt32(6),r.GetInt32(11))}\n{label}";
                            if(status=="review")text+="\nData e condizioni riportate sopra sono quelle originali, non confermate. Contatta lo staff.";
                            if(status is "forming" or "pending_staff")
                            {
                                text+="\n⏰ Adesioni entro "+TelegramPresentation.Deadline(new DateTimeOffset(r.GetDateTime(10)))+".\nNon è una prenotazione confermata. Caparra e conferma sono gestite dallo staff.";
                                if(chat==settings.CommunityChatId)
                                    markup=JsonSerializer.SerializeToElement(new{inline_keyboard=new[]{new[]{new{text=r.GetInt32(5)>=r.GetInt32(6)?"Iscriviti alla lista d’attesa":"Partecipa a questa partita",url="https://t.me/FullMetalPaintballBot?start=match_"+match.Value.ToString("N")}}}});
                            }
                            if(chat==settings.StaffChatId)
                            {
                                List<object[]> staffButtons=[];
                                if(settings.SafeAdminUrl is string adminUrl) staffButtons.Add([new{text="Apri gestionale",url=adminUrl}]);
                                if(r.GetBoolean(14) && status is "forming" or "pending_staff" or "confirmed")
                                    staffButtons.Add([new{text="Contatta organizzatore",url="tg://user?id="+r.GetInt64(13).ToString(System.Globalization.CultureInfo.InvariantCulture)}]);
                                else if(status is "forming" or "pending_staff") text+="\nContatto organizzatore: autorizzazione non ancora concessa. Il referente può abilitarla dal bot.";
                                if(staffButtons.Count>0) markup=JsonSerializer.SerializeToElement(new{inline_keyboard=staffButtons});
                            }
                        }
                    }
                    finally{await db.Database.CloseConnectionAsync();}
                    // Never create a replacement post after an ambiguous initial send or deleted original.
                    result=text==null || (chat==settings.CommunityChatId && kind!="proposal_created" && !editId.HasValue)
                        ?new("failed"):await delivery.SendAsync(settings,chat,text,markup,null,ct,editId);
                }
                else result=new("failed");
            }
            catch(Exception ex) when(ex is JsonException or InvalidOperationException or KeyNotFoundException)
            {result=new("failed");}
            var finish=clock.GetUtcNow();
            var state=result.Outcome=="sent"?"sent":result.Outcome=="retry"&&attempts<5?"pending":"failed";
            await using(var tx=await db.Database.BeginTransactionAsync(ct))
            {
                if(result.Outcome=="retry")
                {
                    var until=finish.AddSeconds(Math.Clamp(result.RetrySeconds,1,86400));
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        UPDATE telegram_community.delivery_control SET paused_until=GREATEST(paused_until,{until}),updated_at={finish}
                        WHERE singleton
                        """,ct);
                }
                var changed=await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE telegram_community.notifications SET state={state},lease_until=NULL,
                    next_attempt_at={finish.AddSeconds(Math.Clamp(result.RetrySeconds,1,86400))},
                    sent_at={(state=="sent"?(DateTimeOffset?)finish:null)},telegram_message_id={result.MessageId}
                    WHERE id={id} AND state='sending' AND attempts={attempts}
                    """,ct);
                if(changed==1&&state=="sent"&&kind=="proposal_created"&&match.HasValue&&chat==settings.CommunityChatId)
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        UPDATE telegram_community.matches SET community_message_id={result.MessageId}
                        WHERE id={match.Value} AND community_message_id IS NULL
                        """,ct);
                await tx.CommitAsync(ct);
            }
            logger?.LogInformation("Telegram outbox: {Kind}, queue {QueueMs} ms, delivery {DeliveryMs} ms, {Outcome}",kind,Math.Max(0,(long)(now-created).TotalMilliseconds),deliveryTimer.ElapsedMilliseconds,result.Outcome);
            processed++;
            if(result.Outcome=="retry")break;
        }
        return processed;
    }
}
// Coalescing wake-up; durable outbox and periodic polling remain authoritative.
public sealed class TelegramOutboxWakeup
{
    private readonly SemaphoreSlim signal = new(0,1);
    public void Notify() { try { signal.Release(); } catch(SemaphoreFullException) {} }
    public Task<bool> WaitAsync(CancellationToken ct) => signal.WaitAsync(TimeSpan.FromSeconds(15),ct);
}

public sealed class TelegramCommunityWorker(IServiceScopeFactory scopes,IOptions<TelegramWebhookSettings> options,
    ILogger<TelegramCommunityWorker> logger,TelegramOutboxWakeup wakeup):BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => Task.WhenAll(DispatchLoop(stoppingToken),MaintenanceLoop(stoppingToken));

    private async Task DispatchLoop(CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            var settings=options.Value;
            if(settings.CanDeliver)
            {
                try
                {
                    using var scope=scopes.CreateScope();
                    var db=scope.ServiceProvider.GetRequiredService<TesseramentoDbContext>();
                    if(await TelegramCommunitySchema.IsAvailableAsync(db,ct))
                    {
                        var processed=await scope.ServiceProvider.GetRequiredService<TelegramOutboxService>().DrainAsync(settings,10,ct);
                        if(processed==10) wakeup.Notify();
                    }
                }
                catch(OperationCanceledException) when(ct.IsCancellationRequested){break;}
                catch(Exception){logger.LogWarning("Telegram dispatcher cycle failed; inspect database and configuration.");}
            }
            await wakeup.WaitAsync(ct);
        }
    }

    private async Task MaintenanceLoop(CancellationToken ct)
    {
        var nextRetention=DateTimeOffset.MinValue;
        while(!ct.IsCancellationRequested)
        {
            var settings=options.Value;
            if(settings.CanDeliver)
            {
                try
                {
                    using var scope=scopes.CreateScope();
                    var db=scope.ServiceProvider.GetRequiredService<TesseramentoDbContext>();
                    if(await TelegramCommunitySchema.IsAvailableAsync(db,ct))
                    {
                        var expired=await scope.ServiceProvider.GetRequiredService<TelegramExpiryService>().ExpireAsync(settings.CommunityChatId,settings.StaffChatId,25,ct);
                        var reconciled=await scope.ServiceProvider.GetRequiredService<TelegramBookingSyncService>().ReconcileAsync(settings.CommunityChatId,settings.StaffChatId,25,ct);
                        if(expired>0 || reconciled>0) wakeup.Notify();
                        var privacy=scope.ServiceProvider.GetRequiredService<TelegramPrivacyService>();
                        await privacy.PruneAsync(ct);
                        if(DateTimeOffset.UtcNow>=nextRetention)
                        {
                            nextRetention=DateTimeOffset.UtcNow.AddHours(1);
                            var removed=await privacy.PruneHistoryAsync(ct);
                            logger.LogInformation("Telegram retention cycle: {Removed} historical rows removed.",removed);
                        }
                    }
                }
                catch(OperationCanceledException) when(ct.IsCancellationRequested){break;}
                catch(Exception){logger.LogWarning("Telegram maintenance cycle failed; inspect database and configuration.");}
            }
            await Task.Delay(TimeSpan.FromSeconds(15),ct);
        }
    }
}
