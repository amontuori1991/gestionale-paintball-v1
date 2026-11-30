using System.Text.Json;
using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Npgsql;
internal static class TelegramOutboxChecks
{
    private sealed class Delivery:ITelegramDelivery
    {
        public int Calls;
        public Queue<TelegramDeliveryResult> Results=new();
        public Task<TelegramDeliveryResult> SendAsync(TelegramWebhookSettings s,long chat,string text,JsonElement? markup,string? callback,CancellationToken ct)
        {Calls++;return Task.FromResult(Results.Dequeue());}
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
        var uncertain=await Add();fake.Results.Enqueue(new("uncertain"));
        await service.DrainAsync(settings);
        That(await State(uncertain)=="failed","Ambiguous send not retried");
        var lease=await Add("sending");
        await service.DrainAsync(settings);
        That(await State(lease)=="failed","Expired lease not retried");
        Console.WriteLine("PASS TG07B: delivery gate, send, replay, rate-limit retry, ambiguous outcome and expired lease.");
    }
}
