using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Microsoft.EntityFrameworkCore;

internal static class BookingSlotIntegrationChecks
{
    public static async Task Run(DbContextOptions<TesseramentoDbContext> options)
    {
        void That(bool value,string label){if(!value)throw new Exception(label);}
        var day=new DateTime(2027,1,16,0,0,0,DateTimeKind.Utc);
        Partita Game(DateTime date,double hour)=>new(){Data=date,OraInizio=TimeSpan.FromHours(hour),Durata=1.5,Tipo="Adulti",NumeroPartecipanti=8,Nazionalita="ITA",Listino=1};
        async Task<bool> Insert(DateTime date,double hour)
        {
            await using var db=new TesseramentoDbContext(options);
            await using var tx=await db.Database.BeginTransactionAsync();
            await BookingSlotGuard.LockAsync(db);
            if(await BookingSlotGuard.CheckAsync(db,date,TimeSpan.FromHours(hour),1.5)!=null)return false;
            db.Partite.Add(Game(date,hour));
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return true;
        }
        var results=await Task.WhenAll(Insert(day,10),Insert(day,10));
        That(results.Count(x=>x)==1,"Concurrent insert: exactly one succeeds");
        That(!await Insert(day,11.75),"After buffer rejected");
        That(await Insert(day,12),"Exact after buffer accepted");
        That(await Insert(day,8),"Exact before buffer accepted");
        await using(var db=new TesseramentoDbContext(options))
        {
            That(await db.Partite.CountAsync(x=>x.Data==day)==3,"Only accepted inserts persisted");
            await using var tx=await db.Database.BeginTransactionAsync();
            await BookingSlotGuard.LockAsync(db);
            var original=await db.Partite.SingleAsync(x=>x.Data==day&&x.OraInizio==TimeSpan.FromHours(10));
            That(await BookingSlotGuard.CheckAsync(db,day,original.OraInizio,original.Durata,original.Id)==null,"Self excluded");
            original.IsDeleted=true;
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        That(await Insert(day,10),"Deleted booking no longer occupies slot");
        var next=day.AddDays(1);
        await using(var db=new TesseramentoDbContext(options))
        {
            await using var tx=await db.Database.BeginTransactionAsync();
            await BookingSlotGuard.LockAsync(db);
            db.Partite.Add(Game(next,10));
            await db.SaveChangesAsync();
            await tx.RollbackAsync();
        }
        That(await Insert(next,10),"Rolled-back booking does not occupy slot");
        var raceDay=day.AddDays(7);
        That(await Insert(raceDay,8),"Seed move");
        int moveId;
        await using(var db=new TesseramentoDbContext(options))
            moveId=await db.Partite.Where(x=>x.Data==raceDay).Select(x=>x.Id).SingleAsync();
        async Task<bool> Move(int id,double hour)
        {
            await using var db=new TesseramentoDbContext(options);
            await using var tx=await db.Database.BeginTransactionAsync();
            await BookingSlotGuard.LockAsync(db);
            var booking=await db.Partite.SingleAsync(x=>x.Id==id);
            if(await BookingSlotGuard.CheckAsync(db,booking.Data,TimeSpan.FromHours(hour),booking.Durata,id)!=null)return false;
            booking.OraInizio=TimeSpan.FromHours(hour);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return true;
        }
        var race=await Task.WhenAll(Move(moveId,12),Insert(raceDay,12));
        That(race.Count(x=>x)==1,"Concurrent move/insert: one winner");
        await using(var db=new TesseramentoDbContext(options))
        {
            That(await db.Partite.CountAsync(x=>x.Data==raceDay&&x.OraInizio==TimeSpan.FromHours(12))==1,"Single occupied slot");
        }
        // Two independent tracked contexts reproduce a stale administrative edit.
        await using(var stale=new TesseramentoDbContext(options))
        {
            var old=await stale.Partite.SingleAsync(x=>x.Id==moveId);
            That(await Move(moveId,16),"Move while deposit form has stale entity");
            old.Caparra=10;
            await stale.SaveChangesAsync();
        }
        await using(var db=new TesseramentoDbContext(options))
        {
            var actual=await db.Partite.SingleAsync(x=>x.Id==moveId);
            That(actual.OraInizio==TimeSpan.FromHours(16)&&actual.Caparra==10,"Partial update preserves concurrent slot");
        }
        Console.WriteLine("PASS TG11E2: concurrent move/insert and tracked administrative update preserve slot integrity.");
        Console.WriteLine("PASS TG11E1: PostgreSQL concurrent inserts, exact margins, self exclusion, soft deletion and rollback.");
    }
}
