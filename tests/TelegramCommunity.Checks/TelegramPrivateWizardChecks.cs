using System.Text.Json;
using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Npgsql;

internal static class TelegramPrivateWizardChecks
{
    private sealed class Membership : ITelegramMembership
    {
        public bool Allowed {get;set;}=true;
        public Task<bool> IsMemberAsync(long userId,TelegramWebhookSettings settings,CancellationToken ct)=>Task.FromResult(Allowed);
    }
    public static async Task Run(TesseramentoDbContext db,NpgsqlConnection conn)
    {
        void That(bool value,string label){if(!value)throw new Exception(label);}
        var member=new Membership();
        var clock=TimeProvider.System;
        var avail=new TelegramAvailabilityService(db,new PricingCatalogService(db),clock);
        var wizard=new TelegramPrivateWizard(db,new TelegramProposalService(db,avail,clock),avail,member,clock,new TelegramParticipationService(db,clock));
        var settings=new TelegramWebhookSettings{Enabled=true,WebhookSecret=new string('a',48),CommunityChatId=-10001,StaffChatId=-10002};
        string Start(long id,long user,long chat)=>JsonSerializer.Serialize(new{update_id=id,message=new{from=new{id=user,is_bot=false},chat=new{id=chat,type="private"},text="/crea"}});
        TelegramWizardInput Parse(string raw){using var json=JsonDocument.Parse(raw);That(TelegramPrivateWizard.TryParse(json.RootElement,out var input),"Parse");return input!;}
        async Task<long> Count(string sql){await using var cmd=new NpgsqlCommand(sql,conn);return Convert.ToInt64(await cmd.ExecuteScalarAsync());}
        using(var forged=JsonDocument.Parse(Start(9001,700,701))) That(!TelegramPrivateWizard.TryParse(forged.RootElement,out _),"Forged private chat");
        var menu=Parse(JsonSerializer.Serialize(new{update_id=8999,message=new{from=new{id=700,is_bot=false},chat=new{id=700,type="private"},text="/start"}}));
        That(menu.Action=="menu","Start opens main menu");
        That(await wizard.HandleAsync(menu,settings,default)==TelegramIngressResult.Recorded,"Menu reply");
        That(await Count("SELECT count(*) FROM telegram_community.proposal_drafts WHERE telegram_user_id=700")==0,"Menu does not create draft");
        That(await Count("SELECT count(*) FROM telegram_community.notifications WHERE dedupe_key='wizard:8999' AND payload->>'text' LIKE '%Benvenuto%'")==1,"Welcome text");
        var first=Parse(Start(9001,700,700));
        That(await wizard.HandleAsync(first,settings,default)==TelegramIngressResult.Recorded,"Start");
        That(await wizard.HandleAsync(first,settings,default)==TelegramIngressResult.Duplicate,"Update replay");
        That(await Count("SELECT count(*) FROM telegram_community.notifications WHERE dedupe_key='wizard:9001'")==1,"Reply dedupe");
        Guid revision;
        await using(var cmd=new NpgsqlCommand("SELECT revision FROM telegram_community.proposal_drafts WHERE telegram_user_id=700",conn))
            revision=(Guid)(await cmd.ExecuteScalarAsync())!;
        var data=TelegramPrivateWizard.Callback(revision,"c","Kids");
        var raw=JsonSerializer.Serialize(new{update_id=9002,callback_query=new{id="abc",from=new{id=700,is_bot=false},message=new{chat=new{id=700,type="private"}},data}});
        That(await wizard.HandleAsync(Parse(raw),settings,default)==TelegramIngressResult.Recorded,"Callback");
        That(await Count("SELECT count(*) FROM telegram_community.proposal_drafts WHERE telegram_user_id=700 AND step='formula' AND category='Kids'")==1,"Category transition");
        var browse=JsonSerializer.Serialize(new{update_id=9004,message=new{from=new{id=700,is_bot=false},chat=new{id=700,type="private"},text="/partite"}});
        That(await wizard.HandleAsync(Parse(browse),settings,default)==TelegramIngressResult.Recorded,"Browse");
        That(await Count("SELECT count(*) FROM telegram_community.notifications WHERE dedupe_key='wizard:9004'")==1,"Browse reply");
        Guid match;
        await using(var cmd=new NpgsqlCommand("SELECT id FROM telegram_community.matches WHERE organizer_id=301 LIMIT 1",conn))
            match=(Guid)(await cmd.ExecuteScalarAsync())!;
        var direct=Parse(JsonSerializer.Serialize(new{update_id=8998,message=new{from=new{id=700,is_bot=false},chat=new{id=700,type="private"},text="/start match_"+match.ToString("N")}}));
        That(direct.Action=="join_v" && direct.Revision==match,"Direct proposal link");
        // Fixed future match relative to wizard clock, independent of CI execution date.
        await using(var cmd=new NpgsqlCommand("""
            UPDATE telegram_community.matches SET starts_at=@start,deadline_at=@deadline WHERE id=@m
            """,conn))
        {
            var day=DateTime.UtcNow.Date.AddDays(14);
            while(day.DayOfWeek!=DayOfWeek.Saturday) day=day.AddDays(1);
            var start=day.AddHours(10);
            cmd.Parameters.AddWithValue("start",start);cmd.Parameters.AddWithValue("deadline",start.AddHours(-24));cmd.Parameters.AddWithValue("m",match);
            await cmd.ExecuteNonQueryAsync();
        }
        TelegramWizardInput Join(long update,string action,string value)=>Parse(JsonSerializer.Serialize(new{update_id=update,callback_query=new{id="join"+update,from=new{id=700,is_bot=false},message=new{chat=new{id=700,type="private"}},data=$"j:{match:N}:{action}:{value}"}}));
        async Task<string> Revision()
        {
            await using var cmd=new NpgsqlCommand("SELECT revision FROM telegram_community.participants WHERE match_id=@m AND telegram_user_id=700",conn);
            cmd.Parameters.AddWithValue("m",match);
            return Convert.ToString(await cmd.ExecuteScalarAsync(),System.Globalization.CultureInfo.InvariantCulture)!;
        }
        var original=Join(9010,"q","0,2");
        That(await wizard.HandleAsync(original,settings,default)==TelegramIngressResult.Recorded,"Join callback");
        var version=await Revision();
        That(version=="1","Initial revision");
        That(await wizard.HandleAsync(Join(9011,"x",version+",0"),settings,default)==TelegramIngressResult.Recorded,"Withdrawal callback");
        That(await Revision()=="2","Withdrawal revision");
        That(await wizard.HandleAsync(Join(9012,"q","0,2"),settings,default)==TelegramIngressResult.Recorded,"Stale reply");
        That(await Revision()=="2","Stale join did not reactivate");
        That(await Count("SELECT count(*) FROM telegram_community.participants WHERE telegram_user_id=700 AND state='withdrawn'")==1,"Still withdrawn");
        That(await Count("SELECT count(*) FROM telegram_community.notifications WHERE dedupe_key='wizard:9012' AND payload->>'text' LIKE '%superato%'")==1,"Stale feedback");
        That(await wizard.HandleAsync(Join(9013,"q","2,2"),settings,default)==TelegramIngressResult.Recorded,"Fresh rejoin");
        That(await Revision()=="3","Fresh rejoin revision");
        That(await wizard.HandleAsync(Join(9014,"x","1,0"),settings,default)==TelegramIngressResult.Recorded,"Old withdrawal callback");
        That(await Revision()=="3","Old withdrawal refused");
        Console.WriteLine("PASS TG06B: browse, private join/withdraw, versioned callbacks and stale replay protection.");
        member.Allowed=false;
        settings.CommunityInviteUrl="https://t.me/+test_invite";
        That(await wizard.HandleAsync(Parse(Start(9003,701,701)),settings,default)==TelegramIngressResult.Recorded,"Nonmember reply");
        That(await Count("SELECT count(*) FROM telegram_community.proposal_drafts WHERE telegram_user_id=701")==0,"Nonmember draft");
        That(await Count("SELECT count(*) FROM telegram_community.notifications WHERE dedupe_key='wizard:9003' AND payload::text LIKE '%https://t.me/+test_invite%'")==1,"Invitation available");
        That(TelegramPrivateWizard.Callback(revision,"f",PricingEntryCodes.AdultUnlimited90Minutes).Length<=64,"Callback size");
        Console.WriteLine("PASS TG05B: private identity binding, membership gate, callbacks, atomic update/reply, duplicate prevention.");
    }
}
