using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Microsoft.EntityFrameworkCore;
using Npgsql;

internal static class TelegramBookingLifecycleChecks
{
    private sealed class FixedClock:TimeProvider
    {
        public override DateTimeOffset GetUtcNow()=>new(2027,3,1,9,0,0,TimeSpan.Zero);
    }
    public static async Task Run(DbContextOptions<TesseramentoDbContext> options)
    {
        void That(bool value,string label){if(!value)throw new Exception(label);}
        var clock=new FixedClock();
        const long community=-10001,staff=-10002;
        var day=new DateTime(2027,3,13,0,0,0,DateTimeKind.Utc);
        var start=new DateTimeOffset(2027,3,13,9,0,0,TimeSpan.Zero);
        const string actor="integration-admin";
        const long user1=99880001,user2=99880002;
        var match1=Guid.NewGuid();var match2=Guid.NewGuid();
        int bookingId, before;
        string original;
        async Task<string> Snapshot(int id)
        {
            await using var db=new TesseramentoDbContext(options);
            var booking=await db.Partite.AsNoTracking().SingleAsync(p=>p.Id==id);
            return System.Text.Json.JsonSerializer.Serialize(booking);
        }
        await using(var db=new TesseramentoDbContext(options))
        {
            var catalog=await new PricingCatalogService(db).GetReadOnlyCatalogAsync();
            var formula=TelegramAvailabilityService.BuildFormulas(catalog,"Adulti").Single(f=>f.Code==PricingEntryCodes.AdultStandard90Minutes);
            var booking=new Partita{Data=day,OraInizio=TimeSpan.FromHours(10),Durata=1.5,Tipo="Adulti",NumeroPartecipanti=8,Nazionalita="ITA",Listino=formula.ListinoId,Caparra=50,Annotazioni="integration original"};
            db.Partite.Add(booking);await db.SaveChangesAsync();bookingId=booking.Id;before=await db.Partite.CountAsync();
            foreach(var pair in new[]{(match1,user1),(match2,user2)})
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO telegram_community.users(telegram_user_id) VALUES ({pair.Item2})");
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO telegram_community.matches(id,organizer_id,category,pricing_code,listino_id,price_per_player,starts_at,duration_minutes,deadline_at,status)
                    VALUES ({pair.Item1},{pair.Item2},'Adulti',{formula.Code},{formula.ListinoId},{formula.PricePerPlayer},{start},90,{start.AddHours(-24)},'pending_staff')
                    """);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO telegram_community.participants(match_id,telegram_user_id,quantity,state) VALUES ({pair.Item1},{pair.Item2},8,'active')");
            }
        }
        original=await Snapshot(bookingId);
        async Task<string> Link(Guid match)
        {
            await using var db=new TesseramentoDbContext(options);
            return (await new TelegramConfirmationService(db,clock).LinkExistingAsync(match,bookingId,actor,community,staff)).Code;
        }
        var results=await Task.WhenAll(Link(match1),Link(match2));
        That(results.Count(x=>x=="confirmed")==1&&results.Count(x=>x=="booking_already_linked")==1,"Concurrent links: one winner");
        var winner=results[0]=="confirmed"?match1:match2;
        That(await Link(winner)=="already_confirmed","Link replay");
        That(await Snapshot(bookingId)==original,"Link does not change booking");
        async Task<long> Count(string sql)
        {
            await using var db=new TesseramentoDbContext(options);
            await db.Database.OpenConnectionAsync();
            await using var cmd=new NpgsqlCommand(sql,(NpgsqlConnection)db.Database.GetDbConnection());
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }
        async Task Edit(Action<Partita> change)
        {
            await using var db=new TesseramentoDbContext(options);
            var booking=await db.Partite.SingleAsync(p=>p.Id==bookingId);
            change(booking);await db.SaveChangesAsync();
        }
        async Task Reconcile()
        {
            await using var db=new TesseramentoDbContext(options);
            await new TelegramBookingSyncService(db,clock).ReconcileAsync(community,staff,100);
        }
        async Task<string> Restore()
        {
            await using var db=new TesseramentoDbContext(options);
            return await new TelegramBookingSyncService(db,clock).RestoreAsync(winner,actor,community,staff);
        }
        async Task<bool> Review()=>await Count($"SELECT count(*) FROM telegram_community.matches WHERE id='{winner}' AND status='confirmed' AND booking_review_required")==1;
        That(await Count($"SELECT count(*) FROM telegram_community.audit_log WHERE match_id='{winner}' AND event_type='staff_linked_booking' AND staff_actor='{actor}'")==1,"Link audit once");
        That(await Count($"SELECT count(*) FROM telegram_community.notifications WHERE match_id='{winner}' AND kind='proposal_confirmed'")==3,"Confirmation recipients once");
        await Edit(p=>p.Caparra=75);await Reconcile();
        That(!await Review(),"Deposit edit ignored");
        await Edit(p=>p.OraInizio=TimeSpan.FromHours(11));await Reconcile();
        That(await Review(),"Changed time suspends confirmation");
        That(await Restore()=="original_not_restored","Cannot restore changed booking");
        await Edit(p=>p.OraInizio=TimeSpan.FromHours(10));await Reconcile();
        That(await Review(),"No automatic reconfirmation");
        That(await Restore()=="restored","Staff restores original");
        That(!await Review(),"Review cleared");
        int closureId;
        await using(var db=new TesseramentoDbContext(options))
        {
            var closure=new CampoChiusura{DataInizio=day,DataFine=day};
            db.CampoChiusure.Add(closure);await db.SaveChangesAsync();closureId=closure.Id;
        }
        await Reconcile();That(await Review(),"New closure suspends confirmation");
        That(await Restore()=="booking_conflict","Closure blocks restore");
        await using(var db=new TesseramentoDbContext(options))
        {
            db.CampoChiusure.Remove(await db.CampoChiusure.SingleAsync(c=>c.Id==closureId));await db.SaveChangesAsync();
        }
        That(await Restore()=="restored","Restore after closure removal");
        int conflictId;
        await using(var db=new TesseramentoDbContext(options))
        {
            // Simulate an external writer bypassing the MVC booking guard.
            var conflict=new Partita{Data=day,OraInizio=TimeSpan.FromHours(11.5),Durata=1,Tipo="Adulti",NumeroPartecipanti=8,Nazionalita="ITA",Listino=2};
            db.Partite.Add(conflict);await db.SaveChangesAsync();conflictId=conflict.Id;
        }
        await Reconcile();That(await Review(),"External overlap or missing buffer suspends confirmation");
        That(await Restore()=="booking_conflict","Overlap blocks restore");
        await using(var db=new TesseramentoDbContext(options))
        {
            db.Partite.Remove(await db.Partite.SingleAsync(p=>p.Id==conflictId));await db.SaveChangesAsync();
        }
        That(await Restore()=="restored","Restore after external conflict removal");
        Console.WriteLine("PASS TG11H6: external booking conflict detected and restoration gated.");
        var unchanged=await Snapshot(bookingId);
        await using(var db=new TesseramentoDbContext(options))
        {
            That(await new TelegramCancellationService(db,clock).CancelAsync(winner,actor,true,community,staff)=="cancelled","Cancel linked proposal");
            That(await db.Partite.CountAsync()==before,"Booking count unchanged");
        }
        That(await Snapshot(bookingId)==unchanged,"Cancellation does not change actual booking");
        That(await Count($"SELECT count(*) FROM telegram_community.matches WHERE id='{winner}' AND status='cancelled' AND booking_id={bookingId}")==1,"Historical link preserved");
        Console.WriteLine("PASS TG11F1: real booking concurrent link, replay, audit, notifications, suspension, restore, closures and cancellation isolation.");
    }
}
