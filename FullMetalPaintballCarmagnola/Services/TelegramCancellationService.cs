using System.Text.Json;
using Full_Metal_Paintball_Carmagnola.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Full_Metal_Paintball_Carmagnola.Services;

public sealed class TelegramCancellationService(TesseramentoDbContext db,TimeProvider clock)
{
    public async Task<string> CancelAsync(Guid match,string actor,bool acknowledgeLinkedBooking,long communityChat,long staffChat,CancellationToken ct=default)
    {
        if(match==Guid.Empty||string.IsNullOrWhiteSpace(actor)||actor.Length>200||communityChat>=0||staffChat>=0||communityChat==staffChat)return "invalid";
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        var conn=(NpgsqlConnection)db.Database.GetDbConnection();
        var tr=(NpgsqlTransaction)tx.GetDbTransaction();
        string status;int? booking;DateTimeOffset start;
        await using(var cmd=new NpgsqlCommand("SELECT status,booking_id,starts_at FROM telegram_community.matches WHERE id=@m FOR UPDATE",conn,tr))
        {
            cmd.Parameters.AddWithValue("m",match);
            await using var r=await cmd.ExecuteReaderAsync(ct);
            if(!await r.ReadAsync(ct))return "missing";
            status=r.GetString(0);booking=r.IsDBNull(1)?null:r.GetInt32(1);start=new(r.GetDateTime(2));
        }
        if(status=="cancelled")return "already_cancelled";
        if(status is not ("forming" or "pending_staff" or "confirmed" or "conflict") || start<=clock.GetUtcNow())return "not_eligible";
        if(booking.HasValue&&!acknowledgeLinkedBooking)return "acknowledgement_required";
        // Never touch Partite or unlink its historical ID.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE telegram_community.matches SET status='cancelled',booking_review_required=false,updated_at=now() WHERE id={match}
            """,ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO telegram_community.audit_log(match_id,event_type,staff_actor) VALUES ({match},'staff_cancelled_proposal',{actor})
            """,ct);
        var recipients=new List<long>{communityChat,staffChat};
        await using(var cmd=new NpgsqlCommand("""
            SELECT DISTINCT telegram_user_id FROM telegram_community.participants WHERE match_id=@m AND state IN ('active','waiting')
            UNION SELECT organizer_id FROM telegram_community.matches WHERE id=@m
            """,conn,tr))
        {
            cmd.Parameters.AddWithValue("m",match);
            await using var r=await cmd.ExecuteReaderAsync(ct);
            while(await r.ReadAsync(ct))recipients.Add(r.GetInt64(0));
        }
        var payload=JsonSerializer.Serialize(new{matchId=match,status="cancelled"});
        foreach(var chat in recipients.Distinct())
        {
            var key=$"staff-cancelled:{match:N}:{chat}";
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO telegram_community.notifications(id,match_id,chat_id,dedupe_key,kind,payload)
                VALUES ({Guid.NewGuid()},{match},{chat},{key},'proposal_cancelled',CAST({payload} AS jsonb))
                ON CONFLICT(dedupe_key) DO NOTHING
                """,ct);
        }
        await tx.CommitAsync(ct);
        return "cancelled";
    }
}
