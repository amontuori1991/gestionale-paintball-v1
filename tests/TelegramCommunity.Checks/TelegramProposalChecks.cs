using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Microsoft.EntityFrameworkCore;
using Npgsql;

internal static class TelegramProposalChecks
{
    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026,12,10,9,0,0,TimeSpan.Zero);
    }

    public static async Task Run(TesseramentoDbContext db, NpgsqlConnection conn)
    {
        // The existing TG02 harness creates a disposable database; TG04 removed its temporary AppSettings.
        // Generate the real EF schema so availability queries exercise actual column mappings.
        await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript());
        var pricing = new PricingCatalogService(db);
        var clock = new FixedClock();
        var availability = new TelegramAvailabilityService(db,pricing,clock);
        var service = new TelegramProposalService(db,availability,clock);
        const long chat = -10001;
        void That(bool value,string reason) { if(!value) throw new Exception(reason); }
        async Task<long> Count(string sql)
        {
            await using var cmd=new NpgsqlCommand(sql,conn);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }
        async Task<TelegramProposalDraft> Step(long u,TelegramProposalDraft? draft,string action,string? value=null,string code="ok")
        {
            var result=await service.ApplyAsync(u,draft?.Revision,action,value,chat,staffChatId:-10002);
            That(result.Code==code,$"{action}: expected {code}, got {result.Code}");
            return result.Draft!;
        }
        async Task<TelegramProposalDraft> Prepare(long user,int quantity)
        {
            var d=await Step(user,null,"start");
            That(d.Step=="category","Initial step");
            d=await Step(user,d,"category","Adulti");
            d=await Step(user,d,"formula",PricingEntryCodes.AdultStandard90Minutes);
            d=await Step(user,d,"date","2026-12-12");
            var slots=await availability.GetProposalSlotsAsync(new DateOnly(2026,12,12),"Adulti",PricingEntryCodes.AdultStandard90Minutes);
            d=await Step(user,d,"slot",slots[0].StartsAt.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
            d=await Step(user,d,"quantity",quantity.ToString());
            return d;
        }

        var start=await Step(300,null,"start");
        var category=await Step(300,start,"category","Kids");
        That((await service.ApplyAsync(300,start.Revision,"category","Adulti",chat)).Code=="stale","Stale revision");
        That((await service.ApplyAsync(300,category.Revision,"formula",PricingEntryCodes.AdultStandard90Minutes,chat)).Code=="invalid_formula","Cross-category formula");
        var resumed=await Step(300,null,"start",code:"resume");
        That(resumed==category,"Resume persisted");
        await Step(300,category,"cancel");
        var draft=await Prepare(301,5);
        var published=await Step(301,draft,"publish",code:"published");
        That(published.PublishedMatchId!=null,"Missing proposal ID");
        var replay=await Step(301,draft,"publish",code:"published");
        That(replay.PublishedMatchId==published.PublishedMatchId,"Publication replay");
        That(await Count("SELECT count(*) FROM telegram_community.matches WHERE organizer_id=301 AND status='forming' AND active_count=5 AND booking_id IS NULL")==1,"Proposal/initial participants");
        That(await Count("SELECT count(*) FROM telegram_community.notifications WHERE kind='proposal_created'")==1,"Outbox dedupe");
        That(await Count("SELECT count(*) FROM telegram_community.audit_log WHERE event_type='proposal_created'")==1,"Audit");
        That(await db.Partite.CountAsync()==0,"Actual booking created");
        var ready=await Prepare(302,8);
        await Step(302,ready,"publish",code:"published");
        That(await Count("SELECT count(*) FROM telegram_community.matches WHERE organizer_id=302 AND status='pending_staff' AND active_count=8")==1,"Threshold");
        await Step(302,ready,"publish",code:"published");
        That(await Count("SELECT count(*) FROM telegram_community.notifications n JOIN telegram_community.matches m ON m.id=n.match_id WHERE m.organizer_id=302 AND n.kind=\'threshold_changed\' AND n.chat_id=-10002")==1,"Initial threshold staff notice once");
        var change=await Prepare(303,4);
        var catalog=await pricing.GetReadOnlyCatalogAsync();
        catalog.GetEntry(PricingEntryCodes.AdultStandard90Minutes)!.Listino2Price+=1;
        catalog.GetEntry(PricingEntryCodes.AdultStandard90Minutes)!.Listino1Price+=1;
        await pricing.SaveCatalogAsync(catalog);
        var reset=await Step(303,change,"publish",code:"recheck_required");
        That(reset.Step=="formula" && reset.PricePerPlayer==null,"Price change reconfirmation");
        var occupied=await Prepare(304,4);
        var local=TimeZoneInfo.ConvertTime(occupied.StartsAt!.Value,TelegramAvailabilityService.RomeZone);
        db.CampoChiusure.Add(new CampoChiusura{DataInizio=local.Date.ToUniversalTime().Date,DataFine=local.Date.ToUniversalTime().Date});
        // Use the application's UTC calendar-date convention explicitly.
        db.ChangeTracker.Entries<CampoChiusura>().Single().Entity.DataInizio=DateTime.SpecifyKind(local.Date,DateTimeKind.Utc);
        db.ChangeTracker.Entries<CampoChiusura>().Single().Entity.DataFine=DateTime.SpecifyKind(local.Date,DateTimeKind.Utc);
        await db.SaveChangesAsync();
        var resetDate=await Step(304,occupied,"publish",code:"recheck_required");
        That(resetDate.Step=="date","Closure recheck");
        That(await Count("SELECT count(*) FROM telegram_community.matches WHERE organizer_id IN (303,304)")==0,"Rejected proposal persisted");
        Console.WriteLine("PASS TG05A: persistent wizard, stale revisions, category, atomic proposal/outbox, replay, threshold, changed price and closure.");
    }
}
