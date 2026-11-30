using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
internal static class TelegramBookingSyncChecks
{
    public static void Run()
    {
        var start=new DateTimeOffset(2026,12,19,9,0,0,TimeSpan.Zero);
        var p=new Partita{Id=42,Data=new DateTime(2026,12,19,0,0,0,DateTimeKind.Utc),OraInizio=TimeSpan.FromHours(10),Durata=1.5,Tipo="Adulti",Listino=2,NumeroPartecipanti=8};
        void That(bool b,string m){if(!b)throw new Exception(m);}
        string? State(DateTimeOffset now)=>TelegramBookingSyncService.NextState(p,"Adulti",PricingEntryCodes.AdultStandard90Minutes,2,8,90,start,now);
        That(State(start.AddHours(-1))==null,"Unchanged");
        p.Caparra=30;p.Annotazioni="test";That(State(start.AddHours(-1))==null,"Non-slot edits");
        p.NumeroPartecipanti=9;That(State(start.AddHours(-1))=="review","Changed count");p.NumeroPartecipanti=8;
        p.OraInizio=TimeSpan.FromHours(11);That(State(start.AddHours(-1))=="review","Changed time");p.OraInizio=TimeSpan.FromHours(10);
        That(State(start.AddMinutes(90))=="completed","Completed");
        p.IsDeleted=true;That(State(start.AddHours(-1))=="cancelled","Deleted");
        That(TelegramBookingSyncService.NextState(null,"Adulti","x",2,8,90,start,start)=="cancelled","Missing");
        Console.WriteLine("PASS TG09B: booking reconciliation decisions, harmless edits, changed slot/count, cancellation and completion.");
    }
}
