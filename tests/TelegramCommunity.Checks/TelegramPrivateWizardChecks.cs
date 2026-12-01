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
        // TG13: use a separate fixture with controlled participants and fresh consent.
        var contactMatch=Guid.NewGuid();
        var contactDay=DateTime.UtcNow.Date.AddDays(28);
        while(contactDay.DayOfWeek!=DayOfWeek.Saturday)contactDay=contactDay.AddDays(1);
        await using(var cmd=new NpgsqlCommand("""
            INSERT INTO telegram_community.users(telegram_user_id) VALUES (97001),(97002),(97003),(97004),(97005) ON CONFLICT DO NOTHING;
            INSERT INTO telegram_community.matches(id,organizer_id,category,pricing_code,listino_id,price_per_player,starts_at,duration_minutes,deadline_at)
            VALUES (@m,97001,'Adulti','adult-standard-1h30',2,30,@start,90,@deadline);
            INSERT INTO telegram_community.participants(match_id,telegram_user_id,quantity,state)
            VALUES (@m,97001,4,'active'),(@m,97002,4,'active'),(@m,97003,8,'active'),(@m,97004,2,'waiting');
            """,conn))
        {
            cmd.Parameters.AddWithValue("m",contactMatch);
            cmd.Parameters.AddWithValue("start",contactDay.AddHours(10));
            cmd.Parameters.AddWithValue("deadline",contactDay.AddHours(-14));
            await cmd.ExecuteNonQueryAsync();
        }
        TelegramWizardInput Contact(long update,long user,string action,string value="")=>Parse(JsonSerializer.Serialize(new{update_id=update,callback_query=new{id="contact"+update,from=new{id=user,is_bot=false},message=new{chat=new{id=user,type="private"}},data=$"j:{contactMatch:N}:{action}:{value}"}}));
        async Task Act(long update,long user,string action,string value="")
            =>That(await wizard.HandleAsync(Contact(update,user,action,value),settings,default)==TelegramIngressResult.Recorded,"Contact action "+action);
        async Task<bool> ReplyContains(long update,string fragment)
        {
            await using var cmd=new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM telegram_community.notifications WHERE dedupe_key=@key AND payload::text LIKE @fragment)",conn);
            cmd.Parameters.AddWithValue("key","wizard:"+update);
            cmd.Parameters.AddWithValue("fragment","%"+fragment+"%");
            return (bool)(await cmd.ExecuteScalarAsync())!;
        }
        await Act(97200,97005,"groups");
        That(!await ReplyContains(97200,"tg://user?id="),"Existing participants not automatically exposed");
        await Act(97201,97001,"qa","1,4");
        That(await Count($"SELECT count(*) FROM telegram_community.audit_log WHERE match_id='{contactMatch}' AND actor_telegram_id=97001 AND event_type='group_contact_on'")==1,"Informed organizer confirmation");
        await Act(97202,97002,"qa","1,4");
        await Act(97203,97003,"qa","1,8");
        await Act(97204,97004,"qa","1,2");
        await Act(97205,97002,"groups");
        That(await ReplyContains(97205,"tg://user?id=97001") && await ReplyContains(97205,"tg://user?id=97003"),"Active peers can contact each other");
        That(!await ReplyContains(97205,"tg://user?id=97004"),"Waiting representative not exposed");
        await Act(97206,97005,"groups");
        That(await ReplyContains(97206,"tg://user?id=97001")&&!await ReplyContains(97206,"tg://user?id=97002"),"Outsider sees opted-in organizer only");
        await Act(97207,97003,"off");
        await Act(97208,97003,"qa","1,8");
        await Act(97209,97002,"groups");
        That(!await ReplyContains(97209,"tg://user?id=97003"),"Opt-out survives quantity confirmation");
        await Act(97210,97002,"request","97003");
        await Act(97211,97002,"request","97003");
        await Act(97212,97005,"request","97003");
        That(await Count($"SELECT count(*) FROM telegram_community.notifications WHERE dedupe_key='group-contact:{contactMatch:N}:97002:97003' AND chat_id=97003")==1,"Private request deduplicated");
        That(await Count($"SELECT count(*) FROM telegram_community.notifications WHERE dedupe_key='group-contact:{contactMatch:N}:97005:97003'")==0,"Outsider request denied");
        Console.WriteLine("PASS TG13: informed default, privacy, peer directory, waiting isolation, persistent opt-out and request deduplication.");
        member.Allowed=false;
        settings.CommunityInviteUrl="https://t.me/+test_invite";
        That(await wizard.HandleAsync(Parse(Start(9003,701,701)),settings,default)==TelegramIngressResult.Recorded,"Nonmember reply");
        That(await Count("SELECT count(*) FROM telegram_community.proposal_drafts WHERE telegram_user_id=701")==0,"Nonmember draft");
        That(await Count("SELECT count(*) FROM telegram_community.notifications WHERE dedupe_key='wizard:9003' AND payload::text LIKE '%https://t.me/+test_invite%'")==1,"Invitation available");
        That(TelegramPrivateWizard.Callback(revision,"f",PricingEntryCodes.AdultUnlimited90Minutes).Length<=64,"Callback size");
        Console.WriteLine("PASS TG05B: private identity binding, membership gate, callbacks, atomic update/reply, duplicate prevention.");
    }
}
