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
    public async Task<int> ReconcileAsync(long communityChat,long staffChat,int limit=25,CancellationToken ct=default)
    {
        if(communityChat>=0||staffChat>=0||communityChat==staffChat||limit is <1 or >100)throw new ArgumentException("Invalid reconciliation configuration.");
        var now=clock.GetUtcNow();
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        await BookingSlotGuard.LockAsync(db,ct);
        var conn=(NpgsqlConnection)db.Database.GetDbConnection();
        var tr=(NpgsqlTransaction)tx.GetDbTransaction();
        // Keep the original match and booking ID for audit. Review is a separate flag,
        // because the existing schema permits booking IDs only in confirmed/completed/cancelled.
        List<(Guid Id,int Booking,string Category,string Code,short Listino,int Count,int Duration,DateTimeOffset Start,bool Review)> rows=[];
        await using(var cmd=new NpgsqlCommand("""
            SELECT id,booking_id,category,pricing_code,listino_id,active_count,duration_minutes,starts_at,booking_review_required
            FROM telegram_community.matches WHERE status='confirmed' 
            ORDER BY booking_checked_at NULLS FIRST,starts_at,id LIMIT @limit FOR UPDATE SKIP LOCKED
            """,conn,tr))
        {
            cmd.Parameters.AddWithValue("limit",limit);
            await using var r=await cmd.ExecuteReaderAsync(ct);
            while(await r.ReadAsync(ct))rows.Add((r.GetGuid(0),r.GetInt32(1),r.GetString(2),r.GetString(3),r.GetInt16(4),r.GetInt32(5),r.GetInt32(6),new DateTimeOffset(r.GetDateTime(7)),r.GetBoolean(8)));
        }
        int changed=0;
        foreach(var row in rows)
        {
            var booking=await db.Partite.AsNoTracking().SingleOrDefaultAsync(p=>p.Id==row.Booking,ct);
            var next=NextState(booking,row.Category,row.Code,row.Listino,row.Count,row.Duration,row.Start,now);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE telegram_community.matches SET booking_checked_at={now} WHERE id={row.Id}",ct);
            if(next==null || (row.Review && next!="cancelled"))continue;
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
                foreach(var chat in recipients.Distinct())
                {
                    var key=$"{kind}:{row.Id:N}:{chat}";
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
}
