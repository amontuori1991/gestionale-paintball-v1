using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
internal static class TelegramBookingLinkChecks
{
    public static void Run()
    {
        var start=new DateTimeOffset(2026,12,19,9,0,0,TimeSpan.Zero);
        var p=new Partita{Id=42,Data=new DateTime(2026,12,19,0,0,0,DateTimeKind.Utc),OraInizio=TimeSpan.FromHours(10),Durata=1.5,Tipo="Adulti",Listino=2,NumeroPartecipanti=8};
        void That(bool b,string m){if(!b)throw new Exception(m);}
        bool Match()=>TelegramConfirmationService.MatchesBooking(p,"Adulti",PricingEntryCodes.AdultStandard90Minutes,2,8,90,start);
        That(Match(),"Exact manual booking");
        p.NumeroPartecipanti=9;That(!Match(),"Count mismatch");p.NumeroPartecipanti=8;
        p.ColpiIllimitati=true;That(!Match(),"Formula mismatch");p.ColpiIllimitati=false;
        p.IsDeleted=true;That(!Match(),"Deleted");p.IsDeleted=false;
        p.OraInizio=TimeSpan.FromHours(10.5);That(!Match(),"Time mismatch");p.OraInizio=TimeSpan.FromHours(10);
        p.Listino=1;That(!Match(),"List mismatch");p.Listino=2;
        p.Caccia=true;That(!Match(),"Extra mismatch");
        Console.WriteLine("PASS TG08C: exact booking identity, count, formula, time, listino and deleted checks (link persistence pending).");
    }
}
