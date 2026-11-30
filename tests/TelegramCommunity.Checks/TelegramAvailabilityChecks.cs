using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Microsoft.EntityFrameworkCore;
using Npgsql;

internal static class TelegramAvailabilityChecks
{
    public static async Task Run(TesseramentoDbContext db, NpgsqlConnection conn)
    {
        void That(bool value, string message) { if (!value) throw new Exception(message); }
        var pricing = new PricingCatalogService(db);
        // Temporary database only. No application bootstrap or production data.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE "AppSettings" ("Key" varchar(100) PRIMARY KEY, "Value" text);
            """);
        var catalog = await pricing.GetReadOnlyCatalogAsync();
        var adults = TelegramAvailabilityService.BuildFormulas(catalog, "Adulti");
        var kids = TelegramAvailabilityService.BuildFormulas(catalog, "Kids");
        That(adults.Count == 7 && adults.Count(x => !x.RequiresStaff) == 5,"Adult formulas");
        That(kids.Count == 4 && kids.Count(x => !x.RequiresStaff) == 3,"Kids formulas");
        That(adults.All(x => x.Category == "Adulti") && kids.All(x => x.Category == "Kids"),"Category isolation");
        That(adults.Where(x=>x.RequiresStaff).All(x=>x.DurationMinutes==null),"Tournament duration");
        That(await db.AppSettings.CountAsync() == 0,"Read unexpectedly wrote catalog");
        var entry = catalog.GetEntry(PricingEntryCodes.AdultStandard90Minutes)!;
        entry.Listino2Price = 37.25m;
        entry.DurationHours = 2m;
        await pricing.SaveCatalogAsync(catalog);
        var read = await pricing.GetReadOnlyCatalogAsync();
        var changed = TelegramAvailabilityService.BuildFormulas(read,"Adulti").Single(x=>x.Code==entry.Code);
        That(changed.PricePerPlayer==37.25m && changed.DurationMinutes==120,"Dynamic list price/duration");
        await db.Database.ExecuteSqlRawAsync("""UPDATE "AppSettings" SET "Value"='not-json'""");
        var rejected = false;
        try { await pricing.GetReadOnlyCatalogAsync(); }
        catch (System.Text.Json.JsonException) { rejected=true; }
        That(rejected,"Invalid catalog did not fail closed");
        db.ChangeTracker.Clear();
        That(await db.AppSettings.Select(x=>x.Value).SingleAsync()=="not-json","Invalid catalog overwritten");
        await db.Database.ExecuteSqlRawAsync("""DROP TABLE "AppSettings" """);

        var date = new DateOnly(2026,12,12);
        var now = new DateTimeOffset(2026,12,10,9,0,0,TimeSpan.Zero);
        var day = date.ToDateTime(TimeOnly.MinValue,DateTimeKind.Utc);
        var zone = TelegramAvailabilityService.RomeZone;
        IReadOnlyList<TelegramAvailableSlot> Slots(int duration=90, IReadOnlyList<Partita>? bookings=null,
            IReadOnlyList<CampoChiusura>? closures=null, DateTimeOffset? at=null, DateOnly? on=null) =>
            TelegramAvailabilityService.BuildProposalSlots(on??date,duration,at??now,bookings??[],closures??[]);
        var free = Slots();
        That(free.Count>0,"Expected free weekend slots");
        That(TimeZoneInfo.ConvertTime(free[0].StartsAt,zone).Hour==9,"Opening hour");
        That(free.All(s=>s.EndsAt-s.StartsAt==TimeSpan.FromMinutes(90)),"Duration");
        That(free.All(s=>s.StartsAt.Offset==TimeSpan.Zero),"UTC");
        That(Slots(on:date.AddDays(2)).Count==0,"Weekday");
        That(Slots(on:date.AddMonths(7)).Count==0,"Horizon");
        That(Slots(at:free[0].StartsAt.AddHours(-24)).All(s=>s.StartsAt>free[0].StartsAt),"Deadline boundary");
        var booking=new Partita{Data=day,OraInizio=TimeSpan.FromHours(11),Durata=1};
        var occupied=Slots(bookings:[booking]);
        That(occupied.Count<free.Count,"Booking ignored");
        That(occupied.All(s=>TimeZoneInfo.ConvertTime(s.EndsAt,zone).TimeOfDay<=TimeSpan.FromHours(10.5)
            || TimeZoneInfo.ConvertTime(s.StartsAt,zone).TimeOfDay>=TimeSpan.FromHours(12.5)),"Buffer conflict");
        booking.IsDeleted=true;
        That(Slots(bookings:[booking]).SequenceEqual(free),"Deleted booking");
        var closed=new CampoChiusura{DataInizio=day,DataFine=day};
        That(Slots(closures:[closed]).Count==0,"Whole day closure");
        closed.OraInizio=TimeSpan.FromHours(10); closed.OraFine=TimeSpan.FromHours(11);
        That(Slots(closures:[closed]).All(s=>TimeZoneInfo.ConvertTime(s.EndsAt,zone).TimeOfDay<=closed.OraInizio.Value
            || TimeZoneInfo.ConvertTime(s.StartsAt,zone).TimeOfDay>=closed.OraFine.Value),"Partial closure");
        var summer=new DateOnly(2027,6,12);
        var summerSlots=Slots(on:summer,at:new DateTimeOffset(2027,6,10,9,0,0,TimeSpan.Zero));
        That(summerSlots.Count>free.Count && summerSlots[0].StartsAt.Hour==7,"Summer/DST");
        Console.WriteLine("PASS TG04: dynamic read-only pricing, adult/kids/tournament separation, weekend, deadline, buffers, closures, UTC/DST.");
    }
}
