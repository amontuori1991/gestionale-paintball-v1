using Full_Metal_Paintball_Carmagnola.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Full_Metal_Paintball_Carmagnola.Services;

public sealed class TelegramModerationService(TesseramentoDbContext db)
{
    // Blocking prevents new bot actions; existing commitments are preserved for staff review.
    public async Task<string> SetBlockedAsync(long user,bool blocked,string actor,CancellationToken ct=default)
    {
        if(user<=0||string.IsNullOrWhiteSpace(actor)||actor.Length>200)return "invalid";
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714620023)",ct);
        var conn=(NpgsqlConnection)db.Database.GetDbConnection();
        var tr=(NpgsqlTransaction)tx.GetDbTransaction();
        await using(var cmd=new NpgsqlCommand("SELECT blocked FROM telegram_community.users WHERE telegram_user_id=@u FOR UPDATE",conn,tr))
        {
            cmd.Parameters.AddWithValue("u",user);
            var current=await cmd.ExecuteScalarAsync(ct);
            if(current is not bool state)return "missing";
            if(state==blocked)return "unchanged";
        }
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE telegram_community.users SET blocked={blocked} WHERE telegram_user_id={user}",ct);
        var kind=blocked?"staff_blocked_user":"staff_unblocked_user";
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO telegram_community.audit_log(actor_telegram_id,event_type,staff_actor) VALUES ({user},{kind},{actor})",ct);
        // Discard ordinary pending replies on both transitions, including replies generated while blocked.
        // Essential lifecycle communications must still reach users with existing commitments.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE telegram_community.notifications SET state='failed',payload=jsonb_build_object(),lease_until=NULL
            WHERE chat_id={user} AND state='pending' AND kind NOT IN ('privacy_reply','proposal_confirmed','booking_review_required','booking_cancelled','proposal_cancelled','proposal_expired')
            """,ct);
        if(blocked)
        {
            // Invalidate only unfinished drafts, not published proposals or actual bookings.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE telegram_community.proposal_drafts SET step='cancelled',revision={Guid.NewGuid()},updated_at=now()
                WHERE telegram_user_id={user} AND step NOT IN ('published','cancelled')
                """,ct);
        }
        await tx.CommitAsync(ct);
        return "updated";
    }
}
