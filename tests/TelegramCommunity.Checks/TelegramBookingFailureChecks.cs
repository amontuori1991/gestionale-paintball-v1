using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Microsoft.EntityFrameworkCore;
using Npgsql;

internal static class TelegramBookingFailureChecks
{
    private sealed class FixedClock(DateTimeOffset now):TimeProvider
    {
        public override DateTimeOffset GetUtcNow()=>now;
    }
    public static async Task Run(DbContextOptions<TesseramentoDbContext> options)
    {
        void That(bool value,string label){if(!value)throw new Exception(label);}
        var clock=new FixedClock(new DateTimeOffset(2027,4,1,9,0,0,TimeSpan.Zero));
        const long community=-10001,staff=-10002,user=99881001;
        const string actor="failure-test-admin";
        async Task<(Guid Match,int Booking,DateTimeOffset Start)> Seed(int offset)
        {
            await using var db=new TesseramentoDbContext(options);
            var day=new DateTime(2027,4,10,0,0,0,DateTimeKind.Utc).AddDays(offset);
            var start=new DateTimeOffset(day.AddHours(8));
            var formula=TelegramAvailabilityService.BuildFormulas(await new PricingCatalogService(db).GetReadOnlyCatalogAsync(),"Adulti")
                .Single(x=>x.Code==PricingEntryCodes.AdultStandard90Minutes);
            var booking=new Partita{Data=day,OraInizio=TimeSpan.FromHours(10),Durata=1.5,Tipo="Adulti",NumeroPartecipanti=8,Nazionalita="ITA",Listino=formula.ListinoId};
            db.Partite.Add(booking);await db.SaveChangesAsync();
            var match=Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO telegram_community.users(telegram_user_id) VALUES ({user}) ON CONFLICT DO NOTHING");
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO telegram_community.matches(id,organizer_id,category,pricing_code,listino_id,price_per_player,starts_at,duration_minutes,deadline_at,status)
                VALUES ({match},{user},'Adulti',{formula.Code},{formula.ListinoId},{formula.PricePerPlayer},{start},90,{start.AddHours(-24)},'pending_staff')
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO telegram_community.participants(match_id,telegram_user_id,quantity,state) VALUES ({match},{user},8,'active')");
            return (match,booking.Id,start);
        }
        async Task<string> Link(Guid match,int booking)
        {
            await using var db=new TesseramentoDbContext(options);
            return (await new TelegramConfirmationService(db,clock).LinkExistingAsync(match,booking,actor,community,staff)).Code;
        }
        async Task Edit(int id,Action<Partita> change)
        {
            await using var db=new TesseramentoDbContext(options);
            var booking=await db.Partite.SingleAsync(p=>p.Id==id);change(booking);await db.SaveChangesAsync();
        }
        async Task<long> Count(string sql)
        {
            await using var db=new TesseramentoDbContext(options);
            await db.Database.OpenConnectionAsync();
            await using var cmd=new NpgsqlCommand(sql,(NpgsqlConnection)db.Database.GetDbConnection());
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }
        async Task Execute(string sql)
        {
            await using var db=new TesseramentoDbContext(options);
            await db.Database.ExecuteSqlRawAsync(sql);
        }
        async Task Reconcile(TimeProvider time)
        {
            await using var db=new TesseramentoDbContext(options);
            await new TelegramBookingSyncService(db,time).ReconcileAsync(community,staff,100);
        }
        async Task<bool> Pending(Guid m)=>await Count($"SELECT count(*) FROM telegram_community.matches WHERE id='{m}' AND status='pending_staff' AND booking_id IS NULL")==1;
        var deleted=await Seed(0);
        That(await Link(deleted.Match,int.MaxValue)=="booking_missing","Missing booking rejected");
        await Edit(deleted.Booking,b=>b.NumeroPartecipanti=9);
        That(await Link(deleted.Match,deleted.Booking)=="booking_mismatch","Participant mismatch rejected");
        await Edit(deleted.Booking,b=>{b.NumeroPartecipanti=8;b.ColpiIllimitati=true;});
        That(await Link(deleted.Match,deleted.Booking)=="booking_mismatch","Formula mismatch rejected");
        await Edit(deleted.Booking,b=>{b.ColpiIllimitati=false;b.IsDeleted=true;});
        That(await Link(deleted.Match,deleted.Booking)=="booking_missing","Soft-deleted booking rejected");
        That(await Pending(deleted.Match),"Failed validations preserve pending state");
        await Edit(deleted.Booking,b=>b.IsDeleted=false);
        That(await Link(deleted.Match,deleted.Booking)=="confirmed","Valid booking can link after rejected attempts");
        await Edit(deleted.Booking,b=>b.IsDeleted=true);
        await Reconcile(clock);
        That(await Count($"SELECT count(*) FROM telegram_community.matches WHERE id='{deleted.Match}' AND status='cancelled' AND booking_id={deleted.Booking}")==1,"Deleted booking reconciled to cancelled");
        await Reconcile(clock);
        That(await Count($"SELECT count(*) FROM telegram_community.audit_log WHERE match_id='{deleted.Match}' AND event_type='booking_cancelled'")==1,"Cancellation audit once");
        That(await Count($"SELECT count(*) FROM telegram_community.notifications WHERE match_id='{deleted.Match}' AND kind='booking_cancelled'")==3,"Cancellation recipients once");

        var completed=await Seed(7);
        That(await Link(completed.Match,completed.Booking)=="confirmed","Completion seed confirmed");
        await Reconcile(new FixedClock(completed.Start.AddMinutes(89)));
        That(await Count($"SELECT count(*) FROM telegram_community.matches WHERE id='{completed.Match}' AND status='confirmed'")==1,"Not completed early");
        await Reconcile(new FixedClock(completed.Start.AddMinutes(90)));
        That(await Count($"SELECT count(*) FROM telegram_community.matches WHERE id='{completed.Match}' AND status='completed' AND booking_id={completed.Booking}")==1,"Completed at scheduled end");
        That(await Count($"SELECT count(*) FROM telegram_community.audit_log WHERE match_id='{completed.Match}' AND event_type='booking_completed'")==1,"Completion audit");
        That(await Count($"SELECT count(*) FROM telegram_community.notifications WHERE match_id='{completed.Match}' AND kind='booking_completed'")==0,"No unagreed completion notification");

        var failure=await Seed(14);
        var before=await Count("SELECT count(*) FROM \"Partite\"");
        // Inject an actual PostgreSQL error at notification insertion, after state and audit writes.
        // Restricted to this test match in the disposable database.
        await Execute($"""
            CREATE FUNCTION telegram_community.test_fail_link_notification() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.match_id = '{failure.Match}'::uuid AND NEW.kind='proposal_confirmed' THEN
                    RAISE EXCEPTION 'injected test failure';
                END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER test_fail_link_notification BEFORE INSERT ON telegram_community.notifications
                FOR EACH ROW EXECUTE FUNCTION telegram_community.test_fail_link_notification();
            """);
        try
        {
            bool failed=false;
            try{await Link(failure.Match,failure.Booking);}
            catch(PostgresException ex) when(ex.SqlState=="P0001"){failed=true;}
            That(failed,"Injected DB failure reached");
            That(await Pending(failure.Match),"State rolled back");
            That(await Count($"SELECT count(*) FROM telegram_community.audit_log WHERE match_id='{failure.Match}'")==0,"Audit rolled back");
            That(await Count($"SELECT count(*) FROM telegram_community.notifications WHERE match_id='{failure.Match}'")==0,"Outbox rolled back");
            That(await Count("SELECT count(*) FROM \"Partite\"")==before,"Booking count unchanged on failure");
        }
        finally
        {
            await Execute("DROP TRIGGER test_fail_link_notification ON telegram_community.notifications; DROP FUNCTION telegram_community.test_fail_link_notification()");
        }
        That(await Link(failure.Match,failure.Booking)=="confirmed","Retry after rollback succeeds");
        That(await Count($"SELECT count(*) FROM telegram_community.audit_log WHERE match_id='{failure.Match}' AND event_type='staff_linked_booking'")==1,"Retry audit once");
        That(await Count($"SELECT count(*) FROM telegram_community.notifications WHERE match_id='{failure.Match}' AND kind='proposal_confirmed'")==3,"Retry outbox once");
        Console.WriteLine("PASS TG11F2: invalid links, soft-deleted booking reconciliation, scheduled completion and atomic rollback on injected notification failure.");
    }
}
