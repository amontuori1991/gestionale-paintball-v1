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
        string Start(long id,long user,long chat)=>JsonSerializer.Serialize(new{update_id=id,message=new{from=new{id=user,is_bot=false},chat=new{id=chat,type="private"},text="/start"}});
        TelegramWizardInput Parse(string raw){using var json=JsonDocument.Parse(raw);That(TelegramPrivateWizard.TryParse(json.RootElement,out var input),"Parse");return input!;}
        async Task<long> Count(string sql){await using var cmd=new NpgsqlCommand(sql,conn);return Convert.ToInt64(await cmd.ExecuteScalarAsync());}
        using(var forged=JsonDocument.Parse(Start(9001,700,701))) That(!TelegramPrivateWizard.TryParse(forged.RootElement,out _),"Forged private chat");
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
        member.Allowed=false;
        That(await wizard.HandleAsync(Parse(Start(9003,701,701)),settings,default)==TelegramIngressResult.Recorded,"Nonmember reply");
        That(await Count("SELECT count(*) FROM telegram_community.proposal_drafts WHERE telegram_user_id=701")==0,"Nonmember draft");
        That(TelegramPrivateWizard.Callback(revision,"f",PricingEntryCodes.AdultUnlimited90Minutes).Length<=64,"Callback size");
        Console.WriteLine("PASS TG05B: private identity binding, membership gate, callbacks, atomic update/reply, duplicate prevention.");
    }
}
