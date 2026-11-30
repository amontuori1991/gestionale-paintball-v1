using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Npgsql;

internal static class TelegramExpiryChecks
{
    private sealed class Clock:TimeProvider
    {public override DateTimeOffset GetUtcNow()=>new(2026,12,19,9,0,0,TimeSpan.Zero);}
    public static async Task Run(TesseramentoDbContext db,NpgsqlConnection conn)
    {
        void That(bool value,string label){if(!value)throw new Exception(label);}
        var service=new TelegramExpiryService(db,new Clock());
        async Task<Guid> Match(int count,string status,DateTimeOffset start)
        {
            var id=Guid.NewGuid();
            await using var cmd=new NpgsqlCommand("""
                INSERT INTO telegram_community.matches(id,organizer_id,category,pricing_code,listino_id,price_per_player,starts_at,duration_minutes,deadline_at,status,booking_id)
                VALUES (@id,800,'Adulti','test',2,30,@start,90,@deadline,@status,CASE WHEN @status='confirmed' THEN 999998 ELSE NULL END);
                INSERT INTO telegram_community.participants(match_id,telegram_user_id,quantity,state) VALUES (@id,800,@q,'active')
                """,conn);
            cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("start",start);cmd.Parameters.AddWithValue("deadline",start.AddHours(-24));cmd.Parameters.AddWithValue("status",status);cmd.Parameters.AddWithValue("q",count);
            await cmd.ExecuteNonQueryAsync();return id;
        }
        async Task<string> Status(Guid id)
        {await using var cmd=new NpgsqlCommand("SELECT status FROM telegram_community.matches WHERE id=@id",conn);cmd.Parameters.AddWithValue("id",id);return (string)(await cmd.ExecuteScalarAsync())!;}
        var now=new Clock().GetUtcNow();
        var low=await Match(7,"forming",now.AddHours(24));
        var pending=await Match(8,"pending_staff",now.AddHours(24));
        var future=await Match(3,"forming",now.AddHours(25));
        var started=await Match(8,"pending_staff",now);
        var confirmed=await Match(8,"confirmed",now);
        await service.ExpireAsync(-10001,-10002,100);
        That(await Status(low)=="expired","Exact T-24h");
        That(await Status(pending)=="pending_staff","Minimum reached");
        That(await Status(future)=="forming","Future preserved");
        That(await Status(started)=="expired","Unconfirmed at start");
        That(await Status(confirmed)=="confirmed","Real booking preserved");
        async Task<long> Notifications()
        {await using var cmd=new NpgsqlCommand("SELECT count(*) FROM telegram_community.notifications WHERE match_id=@id AND kind='proposal_expired'",conn);cmd.Parameters.AddWithValue("id",low);return Convert.ToInt64(await cmd.ExecuteScalarAsync());}
        That(await Notifications()==2,"Community and participant notices");
        await service.ExpireAsync(-10001,-10002,100);
        That(await Notifications()==2,"Replay");
        Console.WriteLine("PASS TG07A: T-24h expiry, pending staff preservation, unconfirmed start expiry, confirmed isolation, notification replay.");
    }
}
