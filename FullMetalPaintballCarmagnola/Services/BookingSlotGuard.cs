using Full_Metal_Paintball_Carmagnola.Models;
using Microsoft.EntityFrameworkCore;

namespace Full_Metal_Paintball_Carmagnola.Services;

// Single-field policy. Future field identity belongs here, not in controllers.
public static class BookingSlotGuard
{
    public static readonly TimeSpan Margin = TimeSpan.FromMinutes(30);
    public static bool IsValid(TimeSpan start,double hours) =>
        double.IsFinite(hours) && hours>0 && hours<=24 && start>=TimeSpan.Zero &&
        start<TimeSpan.FromDays(1) && start+TimeSpan.FromHours(hours)<=TimeSpan.FromDays(1);

    public static bool Overlaps(DateTime date,TimeSpan start,double hours,Partita other,int? excludeId=null)
    {
        if(other.IsDeleted || (excludeId.HasValue&&other.Id==excludeId.Value))return false;
        if(!IsValid(other.OraInizio,other.Durata))return other.Data.Date==date.Date;
        var begin=date.Date.Add(start);
        var end=begin.AddHours(hours);
        var occupied=other.Data.Date.Add(other.OraInizio);
        return begin<occupied.AddHours(other.Durata).Add(Margin) && end>occupied.Subtract(Margin);
    }

    public static async Task LockAsync(TesseramentoDbContext db,CancellationToken ct=default)
    {
        if(db.Database.CurrentTransaction==null)throw new InvalidOperationException("Booking guard requires a transaction.");
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE \"Partite\" IN SHARE ROW EXCLUSIVE MODE",ct);
    }

    public static async Task<string?> CheckAsync(TesseramentoDbContext db,DateTime date,TimeSpan start,double hours,int? excludeId=null,CancellationToken ct=default)
    {
        if(!IsValid(start,hours))return "Orario o durata della partita non validi.";
        var day=DateTime.SpecifyKind(date.Date,DateTimeKind.Utc);
        var from=day.AddDays(-1);var until=day.AddDays(2);
        var existing=await db.Partite.AsNoTracking().Where(p=>!p.IsDeleted&&p.Data>=from&&p.Data<until&&(!excludeId.HasValue||p.Id!=excludeId.Value)).ToListAsync(ct);
        var conflict=existing.FirstOrDefault(p=>Overlaps(day,start,hours,p,excludeId));
        return conflict==null?null:$"Campo già occupato il {conflict.Data:dd/MM/yyyy} alle {conflict.OraInizio:hh\\:mm}. È richiesto un margine di 30 minuti tra le partite.";
    }

    // For Telegram linking only: keep legacy manual closure semantics untouched.
    public static async Task<bool> IsClosedAsync(TesseramentoDbContext db,DateTime date,TimeSpan start,double hours,CancellationToken ct=default)
    {
        if(!IsValid(start,hours))return true;
        var day=DateTime.SpecifyKind(date.Date,DateTimeKind.Utc);
        var end=start.Add(TimeSpan.FromHours(hours));
        var closures=await db.CampoChiusure.AsNoTracking().Where(c=>c.DataInizio<=day&&c.DataFine>=day).ToListAsync(ct);
        return closures.Any(c=>!c.OraInizio.HasValue||!c.OraFine.HasValue||
            (start<c.OraFine.Value&&end>c.OraInizio.Value));
    }
}
