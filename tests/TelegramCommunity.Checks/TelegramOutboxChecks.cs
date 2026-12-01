using System.Text.Json;
using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Npgsql;
internal static class TelegramOutboxChecks
{
    private sealed class Delivery:ITelegramDelivery
    {
        public int Calls;
        public long? LastEditId;
        public string? LastText;
        public string? LastMarkup;
        public Queue<TelegramDeliveryResult> Results=new();
        public Task<TelegramDeliveryResult> SendAsync(TelegramWebhookSettings s,long chat,string text,JsonElement? markup,string? callback,CancellationToken ct,long? editMessageId=null)
        {Calls++;LastEditId=editMessageId;LastText=text;LastMarkup=markup?.GetRawText();return Task.FromResult(Results.Dequeue());}
    }
    public static async Task Run(TesseramentoDbContext db,NpgsqlConnection conn)
    {
        void That(bool b,string m){if(!b)throw new Exception(m);}
        var fake=new Delivery();var service=new TelegramOutboxService(db,fake,TimeProvider.System);
        var settings=new TelegramWebhookSettings{Enabled=true,WebhookSecret=new string('x',48),BotToken="123:test_token",CommunityChatId=-10001,StaffChatId=-10002};
        // Isolate notifications from earlier checks inside the disposable database.
        await using(var cmd=new NpgsqlCommand("UPDATE telegram_community.notifications SET state='failed'",conn))await cmd.ExecuteNonQueryAsync();
        async Task<Guid> Add(string state="pending")
        {
            var id=Guid.NewGuid();
            await using var cmd=new NpgsqlCommand("""
                INSERT INTO telegram_community.notifications(id,chat_id,dedupe_key,kind,payload,state,lease_until)
                VALUES (@id,700,@key,'wizard_reply','{"text":"test"}',@state,now()-interval '1 minute')
                """,conn);
            cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("key",id.ToString());cmd.Parameters.AddWithValue("state",state);
            await cmd.ExecuteNonQueryAsync();return id;
        }
        async Task<string> State(Guid id)
        {await using var cmd=new NpgsqlCommand("SELECT state FROM telegram_community.notifications WHERE id=@id",conn);cmd.Parameters.AddWithValue("id",id);return (string)(await cmd.ExecuteScalarAsync())!;}
        var sent=await Add();
        That(await service.DrainAsync(settings)==0&&fake.Calls==0,"Disabled delivery");
        settings.DeliveryEnabled=true;
        fake.Results.Enqueue(new("sent",1234));
        That(await service.DrainAsync(settings)==1&&await State(sent)=="sent","Send");
        That(await service.DrainAsync(settings)==0&&fake.Calls==1,"No duplicate");
        var retry=await Add();fake.Results.Enqueue(new("retry",null,60));
        await service.DrainAsync(settings);
        That(await State(retry)=="pending","Rate limit retry");
        var duringPause=await Add();
        var callsBeforePause=fake.Calls;
        That(await service.DrainAsync(settings)==0&&fake.Calls==callsBeforePause,"Global pause protects other notifications");
        That(await State(duringPause)=="pending","Pause preserves pending rows");
        // Simulate elapsed cooldown without waiting in CI.
        await using(var cmd=new NpgsqlCommand("UPDATE telegram_community.delivery_control SET paused_until=now()-interval '1 second'; UPDATE telegram_community.notifications SET state='failed' WHERE id='"+duringPause+"'",conn))await cmd.ExecuteNonQueryAsync();
        var uncertain=await Add();fake.Results.Enqueue(new("uncertain"));
        await service.DrainAsync(settings);
        That(await State(uncertain)=="failed","Ambiguous send not retried");
        var lease=await Add("sending");
        await service.DrainAsync(settings);
        That(await State(lease)=="failed","Expired lease not retried");
        // Use an existing disposable proposal; isolate the retry left by the preceding check.
        await using(var cmd=new NpgsqlCommand("UPDATE telegram_community.notifications SET state='failed' WHERE state='pending'",conn))await cmd.ExecuteNonQueryAsync();
        Guid match;
        await using(var cmd=new NpgsqlCommand("SELECT id FROM telegram_community.matches WHERE organizer_id=301 LIMIT 1",conn))match=(Guid)(await cmd.ExecuteScalarAsync())!;
        async Task AddCommunity(string kind,long chat=-10001)
        {
            await using var cmd=new NpgsqlCommand("""
                INSERT INTO telegram_community.notifications(id,match_id,chat_id,dedupe_key,kind,payload)
                VALUES (@id,@match,@chat,@key,@kind,jsonb_build_object())
                """,conn);
            var id=Guid.NewGuid();cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("match",match);
            cmd.Parameters.AddWithValue("key",id.ToString());cmd.Parameters.AddWithValue("kind",kind);cmd.Parameters.AddWithValue("chat",chat);await cmd.ExecuteNonQueryAsync();
        }
        await AddCommunity("proposal_created");fake.Results.Enqueue(new("sent",555));
        await service.DrainAsync(settings);
        That(fake.LastEditId==null,"First publication sends");
        await AddCommunity("participation_changed");fake.Results.Enqueue(new("sent",555));
        await service.DrainAsync(settings);
        That(fake.LastEditId==555,"Participation edits original");
        await AddCommunity("proposal_expired");fake.Results.Enqueue(new("sent",555));
        await service.DrainAsync(settings);
        That(fake.LastEditId==555,"Expiry edits original");
        await AddCommunity("threshold_changed",-10002);fake.Results.Enqueue(new("sent",777));
        await service.DrainAsync(settings);
        That(fake.LastEditId==null,"First staff publication");
        await AddCommunity("threshold_changed",-10002);fake.Results.Enqueue(new("sent",777));
        await service.DrainAsync(settings);
        That(fake.LastEditId==777,"Staff updates original message");
        That(fake.LastText!.Contains("Lista d'attesa"),"Waiting count displayed");
        That(TelegramPresentation.Players(2,16,0).Contains("2/8") && TelegramPresentation.Players(16,16,2).Contains("Lista d'attesa: 2"),"Minimum and waiting presentation");
        var wakeup=new TelegramOutboxWakeup();
        wakeup.Notify();wakeup.Notify();
        using(var shortTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(1)))
        {
            That(await wakeup.WaitAsync(shortTimeout.Token),"Immediate coalesced wakeup");
        }
        const long blockedUser=99881234;
        await using(var cmd=new NpgsqlCommand("INSERT INTO telegram_community.users(telegram_user_id) VALUES (99881234)",conn))await cmd.ExecuteNonQueryAsync();
        async Task<Guid> AddPrivate(string kind)
        {
            var id=Guid.NewGuid();
            await using var cmd=new NpgsqlCommand("""
                INSERT INTO telegram_community.notifications(id,match_id,chat_id,dedupe_key,kind,payload)
                VALUES (@id,@match,@chat,@key,@kind,'{"text":"test"}'::jsonb)
                """,conn);
            cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("match",match);
            cmd.Parameters.AddWithValue("chat",blockedUser);cmd.Parameters.AddWithValue("key",id.ToString());cmd.Parameters.AddWithValue("kind",kind);
            await cmd.ExecuteNonQueryAsync();return id;
        }
        var ordinary=await AddPrivate("wizard_reply");
        var essential=await AddPrivate("proposal_cancelled");
        var moderation=new TelegramModerationService(db);
        That(await moderation.SetBlockedAsync(blockedUser,true,"test-admin")=="updated","Block notification test");
        That(await State(ordinary)=="failed"&&await State(essential)=="pending","Block preserves essential notices");
        var duringBlock=await AddPrivate("wizard_reply");
        var privacy=await AddPrivate("privacy_reply");
        fake.Results.Enqueue(new("sent",901));fake.Results.Enqueue(new("sent",902));
        That(await service.DrainAsync(settings)==2,"Only essential and privacy delivered");
        That(await State(essential)=="sent"&&await State(privacy)=="sent"&&await State(duringBlock)=="failed","Essential notices delivered during block");
        var beforeUnblock=await AddPrivate("wizard_reply");
        That(await moderation.SetBlockedAsync(blockedUser,false,"test-admin")=="updated","Unblock");
        That(await State(beforeUnblock)=="failed","No stale replies after unblock");
        Console.WriteLine("PASS TG11H1: essential notices and privacy survive blocking; ordinary stale replies discarded.");
        Console.WriteLine("PASS TG11C: global cooldown blocks all pending sends and survives a new drain.");
        Console.WriteLine("PASS TG11B: first community publication and subsequent edits reuse message ID.");
        Console.WriteLine("PASS TG07B: delivery gate, send, replay, rate-limit retry, ambiguous outcome and expired lease.");
    }
}
