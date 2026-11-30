using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Npgsql;
internal static class TelegramModerationChecks
{
    public static async Task Run(TesseramentoDbContext db,NpgsqlConnection conn)
    {
        const long id=987654321;
        await using(var cmd=new NpgsqlCommand("INSERT INTO telegram_community.users(telegram_user_id) VALUES (987654321)",conn))await cmd.ExecuteNonQueryAsync();
        var service=new TelegramModerationService(db);
        void That(bool value,string label){if(!value)throw new Exception(label);}
        That(await service.SetBlockedAsync(id,true,"test-admin")=="updated","Block");
        That(await service.SetBlockedAsync(id,true,"test-admin")=="unchanged","Replay");
        await using(var cmd=new NpgsqlCommand("SELECT blocked FROM telegram_community.users WHERE telegram_user_id=987654321",conn))
            That((bool)(await cmd.ExecuteScalarAsync())!,"Persist blocked");
        That(await service.SetBlockedAsync(id,false,"test-admin")=="updated","Unblock");
        That(await service.SetBlockedAsync(id,true,"")=="invalid","Actor mandatory");
        await using(var cmd=new NpgsqlCommand("SELECT count(*) FROM telegram_community.audit_log WHERE actor_telegram_id=987654321 AND staff_actor='test-admin'",conn))
            That(Convert.ToInt64(await cmd.ExecuteScalarAsync())==2,"Audit once per change");
        Console.WriteLine("PASS TG10A: persisted moderation, idempotency, mandatory actor and audit.");
    }
}
