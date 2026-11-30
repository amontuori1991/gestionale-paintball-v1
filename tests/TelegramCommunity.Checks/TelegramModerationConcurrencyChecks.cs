using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Microsoft.EntityFrameworkCore;
using Npgsql;

internal static class TelegramModerationConcurrencyChecks
{
    private sealed class Clock:TimeProvider
    {public override DateTimeOffset GetUtcNow()=>new(2027,5,1,9,0,0,TimeSpan.Zero);}
    public static async Task Run(DbContextOptions<TesseramentoDbContext> options)
    {
        void That(bool b,string m){if(!b)throw new Exception(m);}
        const long organizer=99883001,blocked=99883002,other=99883003;
        var match=Guid.NewGuid();
        await using(var db=new TesseramentoDbContext(options))
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO telegram_community.users(telegram_user_id) VALUES ({organizer}),({blocked}),({other});
                INSERT INTO telegram_community.matches(id,organizer_id,category,pricing_code,listino_id,price_per_player,starts_at,duration_minutes,deadline_at)
                VALUES ({match},{organizer},'Adulti','test',2,30,'2027-05-15 10:00+02',90,'2027-05-14 10:00+02');
                """);
        }
        async Task<TelegramParticipationResult> Apply(long u,int? q,CancellationToken ct=default)
        {
            await using var db=new TesseramentoDbContext(options);
            return await new TelegramParticipationService(db,new Clock()).ApplyAsync(u,match,q,-10001,-10002,ct);
        }
        That((await Apply(organizer,16)).ActiveCount==16,"Full match");
        That((await Apply(blocked,4)).Code=="waiting","Waiting group");
        // Hold the moderation transaction lock explicitly, then start a competing withdrawal.
        await using(var db=new TesseramentoDbContext(options))
        {
            await using var tx=await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714620023)");
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE telegram_community.users SET blocked=true WHERE telegram_user_id={blocked}");
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var withdrawal=Apply(organizer,8,timeout.Token);
            await Task.Delay(150);
            That(!withdrawal.IsCompleted,"Participation must wait for moderation lock");
            await tx.CommitAsync();
            That((await withdrawal).ActiveCount==8,"Blocked group not promoted");
        }
        That((await Apply(other,8)).ActiveCount==16,"Blocked queue entry does not obstruct eligible participant");
        await using(var db=new TesseramentoDbContext(options))
        {
            That(await new TelegramModerationService(db).SetBlockedAsync(blocked,false,"concurrency-admin")=="updated","Unblock");
        }
        That((await Apply(other,null)).ActiveCount==12,"Unblocked waiting group promoted when seats free");
        await using(var db=new TesseramentoDbContext(options))
        {
            await db.Database.OpenConnectionAsync();
            await using var cmd=new NpgsqlCommand("SELECT count(*) FROM telegram_community.notifications WHERE match_id=@m AND chat_id=@u AND kind='waitlist_promoted'",(NpgsqlConnection)db.Database.GetDbConnection());
            cmd.Parameters.AddWithValue("m",match);cmd.Parameters.AddWithValue("u",blocked);
            That(Convert.ToInt64(await cmd.ExecuteScalarAsync())==1,"Exactly one promotion");
        }
        Console.WriteLine("PASS TG11H5A: moderation/participation serialization and blocked waitlist head isolation.");
    }
}
