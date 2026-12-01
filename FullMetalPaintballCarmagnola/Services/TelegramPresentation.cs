using Full_Metal_Paintball_Carmagnola.Models;
using System.Globalization;
namespace Full_Metal_Paintball_Carmagnola.Services;

public static class TelegramPresentation
{
    private static readonly CultureInfo Italian=CultureInfo.GetCultureInfo("it-IT");
    public static string Formula(string? code)=>code switch
    {
        PricingEntryCodes.AdultStandard1Hour=>"Partita standard 1 ora",
        PricingEntryCodes.AdultStandard90Minutes=>"Partita standard 1 ora e 30",
        PricingEntryCodes.AdultStandard2Hours=>"Partita standard 2 ore",
        PricingEntryCodes.AdultUnlimited1Hour=>"Partita colpi illimitati 1 ora",
        PricingEntryCodes.AdultUnlimited90Minutes=>"Partita colpi illimitati 1 ora e 30",
        PricingEntryCodes.Kids1Hour=>"Partita Kids 1 ora",
        PricingEntryCodes.Kids90Minutes=>"Partita Kids 1 ora e 30",
        PricingEntryCodes.Kids2Hours=>"Partita Kids 2 ore",
        _=>"Formula paintball"
    };
    public static string Players(int count,int capacity,int waiting=0)
    {
        var text=count<8?$"👥 {count}/8 giocatori necessari — "+(8-count==1?"manca 1 giocatore!":$"mancano {8-count} giocatori!"):
            count>=capacity?$"👥 {count}/{capacity} giocatori — al completo":$"👥 {count} giocatori — minimo raggiunto, {capacity-count} posti disponibili";
        return text+$"\n⏳ Lista d'attesa: {waiting}";
    }
    public static string When(DateTimeOffset start,int minutes)
    {
        var local=TimeZoneInfo.ConvertTime(start,TelegramAvailabilityService.RomeZone);
        return $"{local.ToString("dddd dd/MM/yyyy",Italian)} · {local:HH:mm}–{TimeZoneInfo.ConvertTime(start.AddMinutes(minutes),TelegramAvailabilityService.RomeZone):HH:mm}";
    }
    public static string Deadline(DateTimeOffset deadline)=>TimeZoneInfo.ConvertTime(deadline,TelegramAvailabilityService.RomeZone).ToString("dddd dd/MM/yyyy HH:mm",Italian);
    public static string Price(decimal price)=>price.ToString("0.00",Italian)+" € a persona";
}
