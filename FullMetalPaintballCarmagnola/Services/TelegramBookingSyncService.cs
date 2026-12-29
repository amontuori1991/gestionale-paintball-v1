using System.Text.Json;
using Full_Metal_Paintball_Carmagnola.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Full_Metal_Paintball_Carmagnola.Services;

public sealed class TelegramBookingSyncService(TesseramentoDbContext db,TimeProvider clock)
{
    public static string? NextState(Partita? booking,string category,string code,short listino,int count,int duration,DateTimeOffset start,DateTimeOffset now)
    {
        if(booking==null||booking.IsDeleted)return "cancelled";
        if(!TelegramConfirmationService.MatchesBooking(booking,category,code,listino,count,duration,start))return "review";
        if(start.AddMinutes(duration)<=now)return "completed";
        return null;
    }
    public async Task<int> ReconcileAsync(long communityChat,long staffChat,int limit=25,CancellationToken ct=default, bool reduceWrites=false)
    {
        if(communityChat>=0||staffChat>=0||communityChat==staffChat||limit is <1 or >100)throw new ArgumentException("Invalid reconciliation configuration.");
        var now=clock.GetUtcNow();
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        await BookingSlotGuard.LockAsync(db,ct);
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE \"CampoChiusure\" IN SHARE MODE",ct);
        var conn=(NpgsqlConnection)db.Database.GetDbConnection();
        var tr=(NpgsqlTransaction)tx.GetDbTransaction();
        // Keep the original match and booking ID for audit. Review is a separate flag,
        // because the existing schema permits booking IDs only in confirmed/completed/cancelled.
        List<(Guid Id,int Booking,string Category,string Code,short Listino,int Count,int Duration,DateTimeOffset Start,bool Review,bool Unchecked)> rows=[];
        await using(var cmd=new NpgsqlCommand("""
            SELECT id,booking_id,category,pricing_code,listino_id,active_count,duration_minutes,starts_at,booking_review_required,booking_checked_at IS NULL
            FROM telegram_community.matches WHERE status='confirmed' 
            ORDER BY booking_checked_at NULLS FIRST,starts_at,id LIMIT @limit FOR UPDATE SKIP LOCKED
            """,conn,tr))
        {
            cmd.Parameters.AddWithValue("limit",limit);
            await using var r=await cmd.ExecuteReaderAsync(ct);
            while(await r.ReadAsync(ct))rows.Add((r.GetGuid(0),r.GetInt32(1),r.GetString(2),r.GetString(3),r.GetInt16(4),r.GetInt32(5),r.GetInt32(6),new DateTimeOffset(r.GetDateTime(7)),r.GetBoolean(8),r.GetBoolean(9)));
        }
        int changed=0;
        foreach(var row in rows)
        {
            var booking=await db.Partite.AsNoTracking().SingleOrDefaultAsync(p=>p.Id==row.Booking,ct);
            var next=NextState(booking,row.Category,row.Code,row.Listino,row.Count,row.Duration,row.Start,now);
            if(next==null && (await BookingSlotGuard.IsClosedAsync(db,booking!.Data,booking.OraInizio,booking.Durata,ct) ||
                await BookingSlotGuard.CheckAsync(db,booking.Data,booking.OraInizio,booking.Durata,booking.Id,ct)!=null))next="review";
            // The marker rotates full batches. With room left we checked every unlocked
            // candidate. Preserve the first check and every transition, including deletion.
            var transitionNeeded = next!=null && (!row.Review || next=="cancelled");
            if(!reduceWrites || rows.Count==limit || row.Unchecked || transitionNeeded)
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE telegram_community.matches SET booking_checked_at={now} WHERE id={row.Id}",ct);
            if(!transitionNeeded)continue;
            if(next=="review")
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE telegram_community.matches SET booking_review_required=true,updated_at={now} WHERE id={row.Id}",ct);
            else
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE telegram_community.matches SET status={next},updated_at={now} WHERE id={row.Id}",ct);
            var kind=next switch {"review"=>"booking_review_required","cancelled"=>"booking_cancelled",_=>"booking_completed"};
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO telegram_community.audit_log(match_id,event_type) VALUES ({row.Id},{kind})",ct);
            if(next!="completed")
            {
                var recipients=new List<long>{communityChat,staffChat};
                await using(var cmd=new NpgsqlCommand("SELECT telegram_user_id FROM telegram_community.participants WHERE match_id=@m AND state IN ('active','waiting')",conn,tr))
                {
                    cmd.Parameters.AddWithValue("m",row.Id);
                    await using var r=await cmd.ExecuteReaderAsync(ct);
                    while(await r.ReadAsync(ct))recipients.Add(r.GetInt64(0));
                }
                var payload=JsonSerializer.Serialize(new{matchId=row.Id,status=next});
                var transition=Guid.NewGuid();
                foreach(var chat in recipients.Distinct())
                {
                    var key=$"{kind}:{row.Id:N}:{transition:N}:{chat}";
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO telegram_community.notifications(id,match_id,chat_id,dedupe_key,kind,payload)
                        VALUES ({Guid.NewGuid()},{row.Id},{chat},{key},{kind},CAST({payload} AS jsonb))
                        ON CONFLICT(dedupe_key) DO NOTHING
                        """,ct);
                }
            }
            changed++;
        }
        await tx.CommitAsync(ct);
        return changed;
    }

    // Resolves only after the original agreed booking has been restored.
    // Changed conditions require a fresh agreement, not a silent rewrite.
    public async Task<string> RestoreAsync(Guid match,string actor,long communityChat,long staffChat,CancellationToken ct=default)
    {
        if(match==Guid.Empty||string.IsNullOrWhiteSpace(actor)||actor.Length>200||communityChat>=0||staffChat>=0||communityChat==staffChat)return "invalid";
        var now=clock.GetUtcNow();
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        await BookingSlotGuard.LockAsync(db,ct);
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE \"CampoChiusure\" IN SHARE MODE",ct);
        var conn=(NpgsqlConnection)db.Database.GetDbConnection();
        var tr=(NpgsqlTransaction)tx.GetDbTransaction();
        int booking,count,duration;string category,code;short listino;DateTimeOffset start;
        await using(var cmd=new NpgsqlCommand("""
            SELECT booking_id,category,pricing_code,listino_id,active_count,duration_minutes,starts_at
            FROM telegram_community.matches WHERE id=@m AND status='confirmed' AND booking_review_required FOR UPDATE
            """,conn,tr))
        {
            cmd.Parameters.AddWithValue("m",match);
            await using var r=await cmd.ExecuteReaderAsync(ct);
            if(!await r.ReadAsync(ct))return "not_in_review";
            booking=r.GetInt32(0);category=r.GetString(1);code=r.GetString(2);listino=r.GetInt16(3);count=r.GetInt32(4);duration=r.GetInt32(5);start=new(r.GetDateTime(6));
        }
        var p=await db.Partite.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==booking,ct);
        if(start<=now||NextState(p,category,code,listino,count,duration,start,now)!=null)return "original_not_restored";
        if(await BookingSlotGuard.CheckAsync(db,p!.Data,p.OraInizio,p.Durata,booking,ct)!=null||await BookingSlotGuard.IsClosedAsync(db,p.Data,p.OraInizio,p.Durata,ct))return "booking_conflict";
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE telegram_community.matches SET booking_review_required=false,updated_at={now},booking_checked_at={now} WHERE id={match}",ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO telegram_community.audit_log(match_id,event_type,staff_actor) VALUES ({match},'staff_restored_booking',{actor})",ct);
        var recipients=new List<long>{communityChat,staffChat};
        await using(var cmd=new NpgsqlCommand("SELECT telegram_user_id FROM telegram_community.participants WHERE match_id=@m AND state IN ('active','waiting')",conn,tr))
        {
            cmd.Parameters.AddWithValue("m",match);
            await using var r=await cmd.ExecuteReaderAsync(ct);
            while(await r.ReadAsync(ct))recipients.Add(r.GetInt64(0));
        }
        var revision=Guid.NewGuid();
        var payload=JsonSerializer.Serialize(new{matchId=match,status="confirmed"});
        foreach(var chat in recipients.Distinct())
        {
            var key=$"restored:{match:N}:{revision:N}:{chat}";
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO telegram_community.notifications(id,match_id,chat_id,dedupe_key,kind,payload)
                VALUES ({Guid.NewGuid()},{match},{chat},{key},'proposal_confirmed',CAST({payload} AS jsonb))
                """,ct);
        }
        await tx.CommitAsync(ct);
        return "restored";
    }
}
