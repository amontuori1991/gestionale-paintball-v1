using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Controllers;
internal static class TelegramConfirmationChecks
{
    public static void Run()
    {
        var date=new DateTime(2026,12,19,0,0,0,DateTimeKind.Utc);
        var occupied=new Partita{Data=date,OraInizio=TimeSpan.FromHours(10),Durata=1.5};
        var day=DisponibilitaCampoController.BuildGiorno(date,new List<Partita>{occupied},new List<CampoChiusura>());
        if(day.IsAvailable(TimeSpan.FromHours(10),TimeSpan.FromHours(11)))throw new Exception("Occupied slot");
        if(day.IsAvailable(TimeSpan.FromHours(11.5),TimeSpan.FromHours(12.5)))throw new Exception("Buffer");
        if(!day.IsAvailable(TimeSpan.FromHours(12),TimeSpan.FromHours(13)))throw new Exception("Available slot");
        Console.WriteLine("PASS TG08A: shared availability and buffer checks (confirmation persistence integration pending).");
    }
}
