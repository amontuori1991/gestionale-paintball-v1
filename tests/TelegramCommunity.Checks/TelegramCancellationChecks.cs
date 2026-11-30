using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Microsoft.EntityFrameworkCore;
using Npgsql;
internal static class TelegramCancellationChecks
{
    private sealed class FixedClock:TimeProvider
    {
        public override DateTimeOffset GetUtcNow()=>new(2026,12,10,9,0,0,TimeSpan.Zero);
    }
    public static async Task Run(TesseramentoDbContext db,NpgsqlConnection conn)
    {
        void That(bool value,string label){if(!value)throw new Exception(label);}
        var match=Guid.NewGuid();
        await using(var cmd=new NpgsqlCommand("""
            INSERT INTO telegram_community.users(telegram_user_id) VALUES (99988001) ON CONFLICT DO NOTHING;
            INSERT INTO telegram_community.matches(id,organizer_id,category,pricing_code,listino_id,price_per_player,starts_at,duration_minutes,deadline_at,status,booking_id,booking_review_required)
            VALUES (@m,99988001,'Adulti','test',2,30,'2026-12-19 09:00+00',90,'2026-12-18 09:00+00','confirmed',987654321,true);
            INSERT INTO telegram_community.participants(match_id,telegram_user_id,quantity,state) VALUES (@m,99988001,8,'active');
            """,conn))
        {
            cmd.Parameters.AddWithValue("m",match);await cmd.ExecuteNonQueryAsync();
        }
        var service=new TelegramCancellationService(db,new FixedClock());
        var before=await db.Partite.CountAsync();
        That(await service.CancelAsync(match,"admin",false,-10001,-10002)=="acknowledgement_required","Linked acknowledgement");
        That(await service.CancelAsync(match,"admin",true,-10001,-10002)=="cancelled","Cancel");
        That(await service.CancelAsync(match,"admin",true,-10001,-10002)=="already_cancelled","Replay");
        That(await db.Partite.CountAsync()==before,"Booking count unchanged");
        await using(var cmd=new NpgsqlCommand("""
            SELECT status='cancelled' AND booking_id=987654321 AND NOT booking_review_required AND active_count=8,
            (SELECT count(*) FROM telegram_community.audit_log WHERE match_id=@m AND event_type='staff_cancelled_proposal' AND staff_actor='admin'),
            (SELECT count(*) FROM telegram_community.notifications WHERE match_id=@m AND kind='proposal_cancelled')
            FROM telegram_community.matches WHERE id=@m
            """,conn))
        {
            cmd.Parameters.AddWithValue("m",match);
            await using var r=await cmd.ExecuteReaderAsync();
            That(await r.ReadAsync()&&r.GetBoolean(0)&&r.GetInt64(1)==1&&r.GetInt64(2)==3,"Atomic cancellation, historical link and recipients");
        }
        Console.WriteLine("PASS TG11D: Admin cancellation, explicit linked acknowledgement, replay, preserved history and notification dedupe.");
    }
}
