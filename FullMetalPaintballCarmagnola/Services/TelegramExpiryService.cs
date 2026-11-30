using System.Text.Json;
using Full_Metal_Paintball_Carmagnola.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Full_Metal_Paintball_Carmagnola.Services;

public sealed class TelegramExpiryService(TesseramentoDbContext db, TimeProvider clock)
{
    // Bounded, replay-safe batch. Match row locks serialize with participation and staff confirmation.
    public async Task<int> ExpireAsync(long communityChat, long staffChat, int limit=25, CancellationToken ct=default)
    {
        if(communityChat>=0 || staffChat>=0 || communityChat==staffChat || limit is <1 or >100)
            throw new ArgumentException("Invalid expiry configuration.");
        var now=clock.GetUtcNow();
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        var conn=(NpgsqlConnection)db.Database.GetDbConnection();
        var transaction=(NpgsqlTransaction)tx.GetDbTransaction();
        NpgsqlCommand Command(string sql,params (string,object)[] args)
        {
            var cmd=new NpgsqlCommand(sql,conn,transaction);
            foreach(var (name,value) in args)cmd.Parameters.AddWithValue(name,value);
            return cmd;
        }
        async Task Exec(string sql,params (string,object)[] args)
        {await using var cmd=Command(sql,args);await cmd.ExecuteNonQueryAsync(ct);}
        List<(Guid Id,int Count,string Status)> due=[];
        await using(var cmd=Command("""
            SELECT id,active_count,status FROM telegram_community.matches
            WHERE (status IN ('forming','pending_staff') AND active_count<8 AND deadline_at<=@now)
               OR (status IN ('forming','pending_staff') AND starts_at<=@now)
            ORDER BY deadline_at,id LIMIT @limit FOR UPDATE SKIP LOCKED
            """,("now",now),("limit",limit)))
        await using(var r=await cmd.ExecuteReaderAsync(ct))
            while(await r.ReadAsync(ct))due.Add((r.GetGuid(0),r.GetInt32(1),r.GetString(2)));
        foreach(var item in due)
        {
            // At start time an unconfirmed proposal must never appear to be a booking.
            var reason=item.Count<8?"minimum_not_reached":"not_confirmed_before_start";
            await Exec("UPDATE telegram_community.matches SET status='expired',updated_at=@now WHERE id=@m",("now",now),("m",item.Id));
            await Exec("INSERT INTO telegram_community.audit_log(match_id,event_type) VALUES (@m,'proposal_expired')",("m",item.Id));
            var payload=JsonSerializer.Serialize(new{matchId=item.Id,participants=item.Count,status="expired",reason});
            async Task Notify(long chat,string kind)
            {
                await Exec("""
                    INSERT INTO telegram_community.notifications(id,match_id,chat_id,dedupe_key,kind,payload)
                    VALUES (@id,@m,@chat,@key,@kind,CAST(@payload AS jsonb))
                    ON CONFLICT(dedupe_key) DO NOTHING
                    """,("id",Guid.NewGuid()),("m",item.Id),("chat",chat),("key",$"expiry:{item.Id:N}:{chat}"),("kind",kind),("payload",payload));
            }
            await Notify(communityChat,"proposal_expired");
            if(item.Status=="pending_staff" || item.Count>=8) await Notify(staffChat,"proposal_expired");
            List<long> recipients=[];
            await using(var cmd=Command("""
                SELECT telegram_user_id FROM telegram_community.participants WHERE match_id=@m AND state IN ('active','waiting')
                """,("m",item.Id)))
            await using(var r=await cmd.ExecuteReaderAsync(ct))
                while(await r.ReadAsync(ct))recipients.Add(r.GetInt64(0));
            foreach(var recipient in recipients)await Notify(recipient,"proposal_expired");
        }
        await tx.CommitAsync(ct);
        return due.Count;
    }
}
