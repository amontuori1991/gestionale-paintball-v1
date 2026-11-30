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
        Console.WriteLine("PASS TG11E1: PostgreSQL concurrent inserts, exact margins, self exclusion, soft deletion and rollback.");
    }
}
