using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Npgsql;
internal static class TelegramParticipationChecks
{
    private sealed class Clock:TimeProvider
    { public override DateTimeOffset GetUtcNow()=>new(2026,12,10,9,0,0,TimeSpan.Zero); }
    public static async Task Run(TesseramentoDbContext db,NpgsqlConnection conn)
    {
        void That(bool b,string m){if(!b)throw new Exception(m);}
        var service=new TelegramParticipationService(db,new Clock());
        var id=Guid.NewGuid();
        await using(var cmd=new NpgsqlCommand("""
            INSERT INTO telegram_community.users(telegram_user_id) VALUES (800);
            INSERT INTO telegram_community.matches(id,organizer_id,category,pricing_code,listino_id,price_per_player,starts_at,duration_minutes,deadline_at)
            VALUES (@id,800,'Adulti','test',2,30,'2026-12-19 10:00+01',90,'2026-12-18 10:00+01')
            """,conn))
        {cmd.Parameters.AddWithValue("id",id);await cmd.ExecuteNonQueryAsync();}
        Task<TelegramParticipationResult> Apply(long u,int? q)=>service.ApplyAsync(u,id,q,-10001,-10002);
        That((await Apply(800,5)).ActiveCount==5,"Initial");
        var ready=await Apply(801,3);
        That(ready.ActiveCount==8 && ready.Status=="pending_staff","Threshold");
        That((await Apply(802,8)).ActiveCount==16,"Capacity");
        That((await Apply(803,4)).Code=="waiting","Waitlist");
        That((await Apply(804,1)).Code=="waiting","Second waiting");
        That((await Apply(803,4)).Code=="waiting","Duplicate");
        That((await Apply(801,null)).ActiveCount==13,"FIFO no bypass");
        var promoted=await Apply(800,4);
        That(promoted.ActiveCount==16,"FIFO promotion");
        That((await Apply(804,null)).ActiveCount==16,"Waiting withdrawal");
        That((await Apply(802,null)).ActiveCount==8,"Withdrawal");
        var below=await Apply(803,null);
        That(below.ActiveCount==4 && below.Status=="forming","Threshold reversal");
        await using(var cmd=new NpgsqlCommand("UPDATE telegram_community.matches SET status='confirmed',booking_id=999999 WHERE id=@id",conn))
        {cmd.Parameters.AddWithValue("id",id);await cmd.ExecuteNonQueryAsync();}
        That((await Apply(800,null)).Code=="closed","Confirmed withdrawal denied");
        Console.WriteLine("PASS TG06A: join, threshold, capacity, FIFO whole groups, replay, withdrawal and confirmed guard.");
    }
}
