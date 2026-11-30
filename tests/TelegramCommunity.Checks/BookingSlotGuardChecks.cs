using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
internal static class BookingSlotGuardChecks
{
    public static void Run()
    {
        var date=new DateTime(2026,12,19,0,0,0,DateTimeKind.Utc);
        var existing=new Partita{Id=42,Data=date,OraInizio=TimeSpan.FromHours(10),Durata=1.5};
        void That(bool b,string m){if(!b)throw new Exception(m);}
        bool Conflict(double start,double hours)=>BookingSlotGuard.Overlaps(date,TimeSpan.FromHours(start),hours,existing);
        That(!Conflict(8.5,1),"Exact before margin");
        That(Conflict(8.75,1),"Before margin");
        That(Conflict(10,1),"Same start");
        That(Conflict(11.75,1),"After margin");
        That(!Conflict(12,1),"Exact after margin");
        That(!BookingSlotGuard.Overlaps(date,TimeSpan.FromHours(10),1,existing,42),"Self excluded");
        That(!BookingSlotGuard.Overlaps(date.AddDays(1),TimeSpan.FromHours(10),1,existing),"Different date");
        existing.IsDeleted=true;
        That(!Conflict(10,1),"Deleted excluded");
        existing.IsDeleted=false;existing.OraInizio=TimeSpan.FromHours(23);existing.Durata=1;
        That(BookingSlotGuard.Overlaps(date.AddDays(1),TimeSpan.Zero,1,existing),"Cross midnight buffer");
        That(!BookingSlotGuard.IsValid(TimeSpan.FromHours(23.5),1),"Invalid overnight candidate");
        Console.WriteLine("PASS TG08B: booking slot overlap, exact buffer boundaries, self exclusion, deleted isolation, cross-midnight margin.");
    }
}
