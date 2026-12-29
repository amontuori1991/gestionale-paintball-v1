using System.Net.Http.Json;
using System.Text.Json;
using Full_Metal_Paintball_Carmagnola.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Full_Metal_Paintball_Carmagnola.Services;

public sealed record TelegramDeliveryResult(string Outcome,long? MessageId=null,int RetrySeconds=0)
{
    // An acknowledgement may be throttled while the actual message succeeds.
    public int AckPauseSeconds { get; init; }
}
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
        if(string.IsNullOrEmpty(callback))
            return await SendContentAsync(settings,url,chat,text,markup,editMessageId,null,ct);

        // Only a claimed, committed reply can acknowledge a tap. No success text,
        // background queue or detached requests. Keep the dispatcher lock until both finish.
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(ct);
        if(!settings.LegacyDeliveryTiming) budget.CancelAfter(TimeSpan.FromMilliseconds(250));
        var ack=AcknowledgeAsync(url,callback,budget.Token);
        if(settings.LegacyDeliveryTiming)await ack;
        TelegramDeliveryResult result;
        int pause;
        try
        {
            result=await SendContentAsync(settings,url,chat,text,markup,editMessageId,ack,ct);
        }
        finally { pause=await ack; }
        return pause>0 ? result with { AckPauseSeconds=pause } : result;
    }

    private async Task<int> AcknowledgeAsync(string url,string callback,CancellationToken ct)
    {
        try
        {
            using var response=await http.PostAsJsonAsync(url+"answerCallbackQuery",new{callback_query_id=callback},ct);
            if((int)response.StatusCode!=429)return 0;
            try
            {
                using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                return RetryAfter(json.RootElement);
            }
            catch(Exception ex) when(ex is JsonException or InvalidOperationException or OperationCanceledException or HttpRequestException)
            { return 60; }
        }
        catch(Exception ex) when(ex is HttpRequestException or OperationCanceledException)
        { return 0; }
    }

    private static int RetryAfter(JsonElement root)
        => root.TryGetProperty("parameters",out var p) && p.TryGetProperty("retry_after",out var retry)
            && retry.TryGetInt32(out var n) ? Math.Clamp(n,1,86400) : 60;

    private async Task<TelegramDeliveryResult> SendContentAsync(TelegramWebhookSettings settings,string url,
        long chat,string text,JsonElement? markup,long? editMessageId,Task<int>? ack,CancellationToken ct)
    {
        try
        {
            if(ack is { IsCompletedSuccessfully:true } && ack.Result>0)
                return new("retry",null,ack.Result);
            if(markup.HasValue) markup=await TelegramContactLinks.ResolveAsync(http,url,settings.CommunityChatId,markup.Value,ct);
            var body=new Dictionary<string,object>{{"chat_id",chat},{"text",text}};
            if(markup.HasValue)body["reply_markup"]=markup.Value;
            if(editMessageId.HasValue)
            {
                body["message_id"]=editMessageId.Value;
                if(!markup.HasValue)body["reply_markup"]=new{inline_keyboard=Array.Empty<object>()};
            }
            ct.ThrowIfCancellationRequested();
            if(ack is { IsCompletedSuccessfully:true } && ack.Result>0)
                return new("retry",null,ack.Result);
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
                return new("retry",null,RetryAfter(root));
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
    internal readonly record struct Pass(int Count, TimeSpan? WakeAfter = null);

    public async Task<int> DrainAsync(TelegramWebhookSettings settings,int limit=10,CancellationToken ct=default,bool signalled=false)
        => (await DrainPassAsync(settings,limit,ct,signalled)).Count;

    internal async Task<Pass> DrainPassAsync(TelegramWebhookSettings settings,int limit,CancellationToken ct,bool signalled,bool lookAhead=false)
    {
        if(!settings.CanDeliver)return default;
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
            if(!locked && signalled && !settings.LegacyDeliveryTiming)
            {
                // A local signal can race the current owner's final empty read or last
                // batch. Queue once on the same session, never poll or hold a transaction.
                await using var handoff=new NpgsqlCommand("SELECT pg_advisory_lock(714620022)",dispatcherConnection)
                    { CommandTimeout=10 };
                await handoff.ExecuteNonQueryAsync(ct);
                locked=true;
            }
            if(!locked)
            {
                // A competing owner may already have published a pause before our startup.
                // Only on contention, read its committed hint. Never deliver without the lock.
                var hint=await ReadControlAsync(dispatcherConnection,null,ct,lookAhead);
                if(hint is { } sample && sample.Remaining>TimeSpan.Zero)
                    return new(0,sample.Remaining);
                if(hint?.Upcoming is { } next)return new(0,next-hint.Value.Now);
                return default;
            }
            return await DrainLockedAsync(settings,limit,ct,lookAhead);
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

    // Compare persisted deadlines only with PostgreSQL time. Return durations
    // across the process boundary, never absolute instants for a host to interpret.
    private static async Task<(DateTimeOffset Now,TimeSpan Remaining,DateTimeOffset? Upcoming)?> ReadControlAsync(
        NpgsqlConnection connection,NpgsqlTransaction? transaction,CancellationToken ct,bool lookAhead)
    {
        // Only at startup, after a pulse or when following known work. No extra
        // round trip or queue scan on periodic empty passes. The due index covers this hint.
        const string control="SELECT paused_until,statement_timestamp() FROM telegram_community.delivery_control WHERE singleton";
        const string scheduled="""
            SELECT paused_until,statement_timestamp(),
                (SELECT min(next_attempt_at) FROM telegram_community.notifications
                 WHERE state='pending' AND next_attempt_at>statement_timestamp())
            FROM telegram_community.delivery_control WHERE singleton
            """;
        await using var pause=new NpgsqlCommand(lookAhead?scheduled:control,connection,transaction);
        await using var reader=await pause.ExecuteReaderAsync(ct);
        if(!await reader.ReadAsync(ct))return null;
        var now=reader.GetFieldValue<DateTimeOffset>(1);
        return (now,reader.GetFieldValue<DateTimeOffset>(0)-now,
            lookAhead && !reader.IsDBNull(2)?reader.GetFieldValue<DateTimeOffset>(2):null);
    }

    private async Task<Pass> DrainLockedAsync(TelegramWebhookSettings settings,int limit,CancellationToken ct,bool lookAhead)
    {
        int processed=0;
        DateTimeOffset? upcoming=null;
        for(int i=0;i<limit;i++)
        {
            DateTimeOffset now;
            Guid id=Guid.Empty;Guid? match=null;long chat=0;string kind="",payload="";int attempts=0;DateTimeOffset created=default;
            bool found=false;
            await using(var tx=await db.Database.BeginTransactionAsync(ct))
            {
                var conn=(NpgsqlConnection)db.Database.GetDbConnection();
                var tr=(NpgsqlTransaction)tx.GetDbTransaction();
                var control=await ReadControlAsync(conn,tr,ct,lookAhead && processed==0);
                if(control is not { } sample)return new(processed); // fail closed
                if(sample.Remaining>TimeSpan.Zero)return new(processed,sample.Remaining);
                now=sample.Now;
                if(processed==0)upcoming=sample.Upcoming;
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
                    
                    ORDER BY CASE WHEN kind IN ('wizard_reply','privacy_reply') THEN 0 ELSE 1 END,
                        CASE WHEN kind='wizard_reply' AND attempts=0 THEN next_attempt_at ELSE created_at END,
                        created_at,id LIMIT 1 FOR UPDATE SKIP LOCKED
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
                    if(upcoming>now)return new(processed,upcoming-now);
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
                    var callback=attempts==1 && p.TryGetProperty("callback_query_id",out var cb)&&cb.ValueKind==JsonValueKind.String?cb.GetString():null;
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
            TimeSpan? pauseRemaining=null;
            var finish=clock.GetUtcNow();
            var state=result.Outcome=="sent"?"sent":result.Outcome=="retry"&&attempts<5?"pending":"failed";
            await using(var tx=await db.Database.BeginTransactionAsync(ct))
            {
                if(result.Outcome=="retry" || result.AckPauseSeconds>0)
                {
                    var duration=TimeSpan.FromSeconds(Math.Clamp(Math.Max(result.RetrySeconds,result.AckPauseSeconds),1,86400));
                    // One SQL instant for both the global deadline and the item's retry.
                    // RETURNING captures a longer pause already stored by another writer.
                    await using var update=new NpgsqlCommand("""
                        UPDATE telegram_community.delivery_control
                        SET paused_until=GREATEST(paused_until,statement_timestamp()+@duration),
                            updated_at=statement_timestamp()
                        WHERE singleton RETURNING paused_until,updated_at
                        """,(NpgsqlConnection)db.Database.GetDbConnection(),(NpgsqlTransaction)tx.GetDbTransaction());
                    update.Parameters.AddWithValue("duration",duration);
                    await using var reader=await update.ExecuteReaderAsync(ct);
                    if(!await reader.ReadAsync(ct))throw new InvalidOperationException("Missing delivery control");
                    finish=reader.GetFieldValue<DateTimeOffset>(1);
                    pauseRemaining=reader.GetFieldValue<DateTimeOffset>(0)-finish;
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
            if(pauseRemaining.HasValue)return new(processed,pauseRemaining);
        }
        return new(processed);
    }
}
// Coalescing wake-up; durable outbox and periodic polling remain authoritative.
public sealed class TelegramOutboxWakeup(TimeProvider? timeProvider=null)
{
    // Volatile safety net for a local commit without its normal post-commit pulse.
    // One alarm per instance, independent of the number of concurrent requests.
    private readonly object gate=new();
    private ITimer? alarm;
    private int writing;
    private bool checkDispatch,checkMaintenance;

    internal sealed class WriteWatch(TelegramOutboxWakeup owner) : IDisposable
    {
        private bool closed;
        public void Finish(bool maintenance)
        {
            lock(owner.gate)
            {
                if(closed)return;
                closed=true;
                owner.writing--;
                owner.checkDispatch=true;
                owner.checkMaintenance|=maintenance;
            }
        }
        // Includes ambiguous transaction outcomes. Never acknowledge or replay here.
        public void Dispose()=>Finish(true);
    }

    internal WriteWatch? BeforeWrite(TelegramWebhookSettings settings)
    {
        if(!settings.EconomyIdle || !settings.CanDeliver)return null;
        lock(gate)
        {
            if(alarm==null)
            {
                // Do not keep the request's ExecutionContext alive during long writes.
                using var flow=ExecutionContext.IsFlowSuppressed()?default:ExecutionContext.SuppressFlow();
                alarm=(timeProvider??TimeProvider.System).CreateTimer(_=>Inspect(),
                    null,TelegramCommunityWorker.Legacy,Timeout.InfiniteTimeSpan);
            }
            writing++;
            return new(this);
        }
    }

    private void Inspect()
    {
        lock(gate)
        {
            if(writing>0 || checkDispatch)NotifyDispatch();
            if(checkMaintenance)NotifyMaintenance();
            if(writing>0)
                alarm!.Change(TelegramCommunityWorker.Legacy,Timeout.InfiniteTimeSpan);
            else
            {
                alarm!.Dispose();
                alarm=null;
            }
        }
    }

    internal void Reading(bool urgent)
    {
        lock(gate)
        {
            if(urgent)checkDispatch=false;
            else checkMaintenance=false;
        }
    }

    private readonly SemaphoreSlim signal = new(0,1);
    private readonly SemaphoreSlim maintenance = new(0,1);
    private static void Pulse(SemaphoreSlim target)
    {
        try { target.Release(); } catch(SemaphoreFullException) {}
    }
    public void Notify() { NotifyDispatch(); NotifyMaintenance(); }
    public void NotifyMaintenance() => Pulse(maintenance);
    internal void NotifyDispatch() => Pulse(signal);
    public Task<bool> WaitAsync(CancellationToken ct) => signal.WaitAsync(TimeSpan.FromSeconds(15),ct);
    internal async Task<bool> WaitAsync(bool urgent, TimeSpan delay, TimeProvider clock, CancellationToken ct)
    {
        using var timer = new CancellationTokenSource(delay,clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct,timer.Token);
        try { await (urgent ? signal : maintenance).WaitAsync(linked.Token); return true; }
        catch(OperationCanceledException) when(timer.IsCancellationRequested && !ct.IsCancellationRequested) { return false; }
    }
    internal Task<bool> WaitAsync(bool urgent, TimeSpan delay, CancellationToken ct)
        => (urgent ? signal : maintenance).WaitAsync(delay,ct);
}

public sealed class TelegramCommunityWorker(IServiceScopeFactory scopes,IOptions<TelegramWebhookSettings> options,
    ILogger<TelegramCommunityWorker> logger,TelegramOutboxWakeup wakeup,TimeProvider clock):BackgroundService
{
    internal static readonly TimeSpan Legacy = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan Recovery = TimeSpan.FromMinutes(30);
    // Only the urgent loop owns this hint. Eligibility is checked again under the session lock.
    private bool resumePending;
    private bool startingBatch=true;
    private long maintenanceDue;
    private DateTimeOffset nextRetention = DateTimeOffset.MinValue;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => Task.WhenAll(Loop(true, stoppingToken), Loop(false, stoppingToken));

    private async Task Loop(bool urgent, CancellationToken ct)
    {
        bool signalled=false;
        while (!ct.IsCancellationRequested)
        {
            if (!urgent) Interlocked.Exchange(ref maintenanceDue,0);
            var delay = await CycleAsync(urgent, ct,signalled);
            if (!urgent) Interlocked.Exchange(ref maintenanceDue,(clock.GetUtcNow()+delay).UtcTicks);
            if (delay == TimeSpan.Zero) continue;
            if (urgent || options.Value.PlanIdle)
                signalled=await wakeup.WaitAsync(urgent, delay, clock, ct);
            else
                await Task.Delay(delay, clock, ct);
        }
    }

    // One scoped pass. Never keep a connection, transaction or lock across the wait.
    internal async Task<TimeSpan> CycleAsync(bool urgent, CancellationToken ct,bool signalled=false)
    {
        var settings = options.Value;
        if (!settings.CanDeliver) return Legacy;
        if(settings.EconomyIdle)wakeup.Reading(urgent);
        var cycleStart = clock.GetTimestamp();
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var db = services.GetRequiredService<TesseramentoDbContext>();
            var hint = await TelegramCommunitySchema.CheckAsync(db,
                urgent && settings.PlanIdle ? clock.GetUtcNow()+Legacy : null,ct);
            if (!hint.Available) return Legacy;
            if (urgent)
            {
                if (settings.PlanIdle)
                {
                    if (hint.Maintenance && Interlocked.Read(ref maintenanceDue) > (clock.GetUtcNow()+Legacy).UtcTicks)
                        wakeup.NotifyMaintenance();
                    if (!hint.Work)
                    {
                        resumePending=false;
                        return settings.EconomyIdle ? TelegramIdlePlan.Grid(clock.GetUtcNow()) : Legacy;
                    }
                }
                var pass = await services.GetRequiredService<TelegramOutboxService>()
                    .DrainPassAsync(settings,10,ct,signalled || resumePending,
                        !settings.PlanIdle && (startingBatch || signalled || resumePending));
                startingBatch=pass.Count==10;
                resumePending=pass.WakeAfter.HasValue;
                if (pass.WakeAfter is { } remaining)
                {
                    if(remaining<=TimeSpan.Zero)return TimeSpan.Zero;
                    // During a persisted global pause no item may bypass the deadline.
                    // Signals still interrupt the wait and re-read the shared control row.
                    var cap=settings.EconomyIdle ? TelegramIdlePlan.Grid(clock.GetUtcNow()) : Legacy;
                    return remaining>=cap ? cap : TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds));
                }
                if (pass.Count == 10) return TimeSpan.Zero;
                if (!settings.PlanIdle) return Legacy;
                return await TelegramIdlePlan.DispatchAsync(db, clock, ct, settings.EconomyIdle);
            }

            var expired = await services.GetRequiredService<TelegramExpiryService>()
                .ExpireAsync(settings.CommunityChatId,settings.StaffChatId,25,ct);
            if (expired > 0) wakeup.NotifyDispatch();
            var reconciled = await services.GetRequiredService<TelegramBookingSyncService>()
                .ReconcileAsync(settings.CommunityChatId,settings.StaffChatId,25,ct,reduceWrites:settings.PlanIdle);
            if (reconciled > 0) wakeup.NotifyDispatch();
            var privacy = services.GetRequiredService<TelegramPrivacyService>();
            await privacy.PruneAsync(ct);
            if (clock.GetUtcNow() >= nextRetention)
            {
                var started = clock.GetUtcNow();
                var removed = await privacy.TryPruneHistoryAsync(ct);
                if (removed is null) return Legacy;
                // Round down from the start, not the end of the scan. The first
                // interval is 30–60 minutes, subsequent runs stay on the UTC grid.
                nextRetention = settings.PlanIdle
                    ? started.AddHours(1).AddTicks(-(started.UtcTicks % Recovery.Ticks))
                    : clock.GetUtcNow().AddHours(1);
                logger.LogInformation("Telegram retention cycle: {Removed} historical rows removed.",removed);
            }
            if (!settings.PlanIdle) return Legacy;
            if (expired == 25) return TimeSpan.Zero;
            return await TelegramIdlePlan.MaintenanceAsync(db, clock, nextRetention, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            logger.LogWarning("Telegram {Cycle} cycle failed; inspect database and configuration.",
                urgent ? "dispatch" : "maintenance");
            // An expiry/reconciliation commit may have succeeded before throwing.
            if(!urgent && settings.EconomyIdle)wakeup.NotifyDispatch();
            // Include the bounded handoff in the recovery budget. Avoid tight loops
            // if the database itself has stopped answering.
            if (urgent && (signalled || resumePending) && !settings.LegacyDeliveryTiming)
                return TimeSpan.FromMilliseconds(Math.Max(1000,(Legacy-clock.GetElapsedTime(cycleStart)).TotalMilliseconds));
            return Legacy;
        }
    }
}
