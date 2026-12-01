using System.Text.Json;
using Full_Metal_Paintball_Carmagnola.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Full_Metal_Paintball_Carmagnola.Services;

public sealed record TelegramParticipationResult(string Code, int ActiveCount=0, string? Status=null);
public sealed class TelegramParticipationService(TesseramentoDbContext db, TimeProvider clock)
{
    // All participating writers serialize on the match row. No real booking is created.
    public async Task<TelegramParticipationResult> ApplyAsync(long user, Guid match, int? quantity,
        long communityChat, long staffChat, CancellationToken ct=default, bool useExistingTransaction=false, long? expectedRevision=null)
    {
        if(user<=0 || match==Guid.Empty || quantity is <1 or >16 || communityChat>=0 || staffChat>=0 || communityChat==staffChat)
            return new("invalid");
        await using var owned=useExistingTransaction?null:await db.Database.BeginTransactionAsync(ct);
        var tx=owned??db.Database.CurrentTransaction??throw new InvalidOperationException("Missing transaction");
        var conn=(NpgsqlConnection)db.Database.GetDbConnection();
        var transaction=(NpgsqlTransaction)tx.GetDbTransaction();
        NpgsqlCommand Command(string sql, params (string,object)[] args)
        {
            var cmd=new NpgsqlCommand(sql,conn,transaction);
            foreach(var (name,value) in args) cmd.Parameters.AddWithValue(name,value);
            return cmd;
        }
        async Task<int> Exec(string sql,params (string,object)[] args)
        { await using var cmd=Command(sql,args); return await cmd.ExecuteNonQueryAsync(ct); }
        // Serialize participation and moderation before acquiring any user or match row lock.
        // This avoids reverse lock ordering when a withdrawal promotes another representative.
        await Exec("SELECT pg_advisory_xact_lock(714620023)");
        await Exec("INSERT INTO telegram_community.users(telegram_user_id) VALUES (@u) ON CONFLICT DO NOTHING",("u",user));
        await using(var cmd=Command("SELECT blocked FROM telegram_community.users WHERE telegram_user_id=@u FOR UPDATE",("u",user)))
            if((bool)(await cmd.ExecuteScalarAsync(ct))!) return new("blocked");
        string status; int count,capacity; DateTimeOffset deadline,start; int duration;
        await using(var cmd=Command("SELECT status,active_count,capacity,deadline_at,starts_at,duration_minutes FROM telegram_community.matches WHERE id=@m FOR UPDATE",("m",match)))
        await using(var r=await cmd.ExecuteReaderAsync(ct))
        {
            if(!await r.ReadAsync(ct)) return new("missing");
            status=r.GetString(0);count=r.GetInt32(1);capacity=r.GetInt32(2);
            deadline=new(r.GetDateTime(3));start=new(r.GetDateTime(4));duration=r.GetInt32(5);
        }
        if(status is not ("forming" or "pending_staff")) return new("closed",count,status);
        if(clock.GetUtcNow()>=start) return new("closed",count,status);
        if(quantity!=null && clock.GetUtcNow()>=deadline) return new("deadline",count,status);
        string? previous=null; int oldQuantity=0; long revision=0;
        await using(var cmd=Command("SELECT state,quantity,revision FROM telegram_community.participants WHERE match_id=@m AND telegram_user_id=@u",("m",match),("u",user)))
        await using(var r=await cmd.ExecuteReaderAsync(ct))
            if(await r.ReadAsync(ct)){previous=r.GetString(0);oldQuantity=r.GetInt32(1);revision=r.GetInt64(2);}
        if(expectedRevision.HasValue && expectedRevision.Value!=revision) return new("stale",count,status);
        if(quantity==null && previous is null or "withdrawn") return new("unchanged",count,status);
        if(quantity!=null && previous is "active" or "waiting" && quantity==oldQuantity) return new(previous,count,status);
        if(quantity!=null)
        {
            // A representative cannot hold active places for overlapping matches.
            await using var overlap=Command("""
                SELECT EXISTS(SELECT 1 FROM telegram_community.participants p
                JOIN telegram_community.matches m ON m.id=p.match_id
                WHERE p.telegram_user_id=@u AND p.state IN ('active','waiting') AND m.id<>@m
                AND m.status IN ('forming','pending_staff','confirmed')
                AND m.starts_at<@end AND m.starts_at+make_interval(mins=>m.duration_minutes)>@start)
                """,("u",user),("m",match),("start",start),("end",start.AddMinutes(duration)));
            if((bool)(await overlap.ExecuteScalarAsync(ct))!) return new("overlap",count,status);
        }
        // Keep existing active seats on reductions; increases are all-or-nothing and cannot jump the queue.
        var oldActive=previous=="active"?oldQuantity:0;
        bool waitingExists;
        await using(var cmd=Command("SELECT EXISTS(SELECT 1 FROM telegram_community.participants WHERE match_id=@m AND state='waiting' AND telegram_user_id<>@u AND EXISTS(SELECT 1 FROM telegram_community.users u WHERE u.telegram_user_id=participants.telegram_user_id AND NOT u.blocked))",("m",match),("u",user)))
            waitingExists=(bool)(await cmd.ExecuteScalarAsync(ct))!;
        var next=quantity==null?"withdrawn":
            quantity<=oldActive || (!waitingExists && count-oldActive+quantity<=capacity)?"active":"waiting";
        if(previous=="active" && next=="waiting") return new("increase_unavailable",count,status);
        await Exec("""
            INSERT INTO telegram_community.participants(match_id,telegram_user_id,quantity,state)
            VALUES (@m,@u,@q,@s)
            ON CONFLICT(match_id,telegram_user_id) DO UPDATE SET quantity=EXCLUDED.quantity,state=EXCLUDED.state,
            created_at=CASE WHEN telegram_community.participants.state='waiting' AND EXCLUDED.state='waiting'
                AND telegram_community.participants.quantity=EXCLUDED.quantity THEN telegram_community.participants.created_at ELSE clock_timestamp() END,
            updated_at=now()
            """,("m",match),("u",user),("q",quantity??oldQuantity),("s",next));
        count=count-oldActive+(next=="active"?quantity!.Value:0);
        async Task Notify(long chat,string kind,object payload)
        {
            var id=Guid.NewGuid();
            await Exec("""
                INSERT INTO telegram_community.notifications(id,match_id,chat_id,dedupe_key,kind,payload)
                VALUES (@id,@m,@chat,@key,@kind,CAST(@payload AS jsonb))
                """,("id",id),("m",match),("chat",chat),("key",kind+":"+id),("kind",kind),("payload",JsonSerializer.Serialize(payload)));
        }
        // Strict FIFO, no splitting groups. A group that cannot fit keeps its place.
        while(clock.GetUtcNow()<deadline)
        {
            long candidate; int q;
            await using(var cmd=Command("""
                SELECT p.telegram_user_id,p.quantity FROM telegram_community.participants p
                JOIN telegram_community.users u ON u.telegram_user_id=p.telegram_user_id
                WHERE p.match_id=@m AND p.state='waiting' AND NOT u.blocked
                ORDER BY p.created_at,p.telegram_user_id LIMIT 1
                """,("m",match)))
            await using(var r=await cmd.ExecuteReaderAsync(ct))
            { if(!await r.ReadAsync(ct)) break; candidate=r.GetInt64(0);q=r.GetInt32(1); }
            if(count+q>capacity) break;
            await Exec("UPDATE telegram_community.participants SET state='active',updated_at=now() WHERE match_id=@m AND telegram_user_id=@u",("m",match),("u",candidate));
            count+=q;
            if(candidate==user) next="active";
            await Notify(candidate,"waitlist_promoted",new{matchId=match,quantity=q});
        }
        var newStatus=count>=8?"pending_staff":clock.GetUtcNow()>=deadline?"expired":"forming";
        await Exec("UPDATE telegram_community.matches SET status=@s,updated_at=now() WHERE id=@m",("s",newStatus),("m",match));
        await Exec("INSERT INTO telegram_community.audit_log(match_id,actor_telegram_id,event_type) VALUES (@m,@u,@e)",("m",match),("u",user),("e","participation_"+next));
        await Notify(communityChat,"participation_changed",new{matchId=match,participants=count,capacity,status=newStatus});
        if(status!=newStatus || status=="pending_staff" || newStatus=="pending_staff") await Notify(staffChat,"threshold_changed",new{matchId=match,participants=count,status=newStatus});
        if(owned!=null) await owned.CommitAsync(ct);
        return new(next,count,newStatus);
    }
}
