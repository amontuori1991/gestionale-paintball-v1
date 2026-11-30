using System.Text.Json;
using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Microsoft.EntityFrameworkCore;
using Npgsql;

internal static class TelegramDispatcherConcurrencyChecks
{
    private sealed class Transport:ITelegramDelivery
    {
        public readonly TaskCompletionSource<bool> Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public async Task<TelegramDeliveryResult> SendAsync(TelegramWebhookSettings settings,long chat,string text,JsonElement? markup,string? callback,CancellationToken ct,long? editMessageId=null)
        {
            Interlocked.Increment(ref Calls);
            Entered.TrySetResult(true);
            await Release.Task.WaitAsync(ct);
            return new("sent",456789);
        }
    }

    public static async Task Run(DbContextOptions<TesseramentoDbContext> options)
    {
        void That(bool b,string m){if(!b)throw new Exception(m);}
        var settings=new TelegramWebhookSettings{Enabled=true,DeliveryEnabled=true,WebhookSecret=new string('x',48),BotToken="123:test_token",CommunityChatId=-10001,StaffChatId=-10002};
        var id=Guid.NewGuid();
        await using(var db=new TesseramentoDbContext(options))
        {
            // Isolate this final test from earlier fixtures in the disposable database.
            await db.Database.ExecuteSqlRawAsync("UPDATE telegram_community.notifications SET state='failed' WHERE state IN ('pending','sending'); UPDATE telegram_community.delivery_control SET paused_until=now()-interval '1 second'");
            var payload=JsonSerializer.Serialize(new { text="concurrency test" });
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO telegram_community.notifications(id,chat_id,dedupe_key,kind,payload)
                VALUES ({id},99884567,{id.ToString()},'privacy_reply',CAST({payload} AS jsonb))
                """);
        }
        var transport=new Transport();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        async Task<int> Drain()
        {
            await using var db=new TesseramentoDbContext(options);
            return await new TelegramOutboxService(db,transport,TimeProvider.System).DrainAsync(settings,1,timeout.Token);
        }
        var first=Drain();
        try
        {
            await transport.Entered.Task.WaitAsync(timeout.Token);
            That(await Drain()==0,"Second dispatcher must skip while first sends");
            That(transport.Calls==1,"Duplicate transport call");
        }
        finally{transport.Release.TrySetResult(true);}
        That(await first==1,"First dispatcher completes");
        That(await Drain()==0,"Sent notification not replayed");
        That(transport.Calls==1,"Exactly one transport invocation");
        await using(var db=new TesseramentoDbContext(options))
        {
            await db.Database.OpenConnectionAsync();
            await using var cmd=new NpgsqlCommand("SELECT state,attempts,telegram_message_id FROM telegram_community.notifications WHERE id=@id",(NpgsqlConnection)db.Database.GetDbConnection());
            cmd.Parameters.AddWithValue("id",id);
            await using var r=await cmd.ExecuteReaderAsync();
            That(await r.ReadAsync()&&r.GetString(0)=="sent"&&r.GetInt32(1)==1&&r.GetInt64(2)==456789,"Persisted send receipt");
        }
        Console.WriteLine("PASS TG11H5B: concurrent dispatchers, single transport invocation, persisted receipt and no replay.");
    }
}
