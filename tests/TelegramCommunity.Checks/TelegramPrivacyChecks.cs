using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using System.Text.Json;
using Npgsql;
internal static class TelegramPrivacyChecks
{
    public static async Task Run(TesseramentoDbContext db,NpgsqlConnection conn)
    {
        void That(bool value,string label){if(!value)throw new Exception(label);}
        using var json=JsonDocument.Parse("""{"update_id":999999,"message":{"from":{"id":777,"is_bot":false},"chat":{"id":777,"type":"private"},"text":"/privacy"}}""");
        That(TelegramPrivateWizard.TryParse(json.RootElement,out var input)&&input!.Action=="privacy","Privacy command");
        var id=Guid.NewGuid();
        await using(var cmd=new NpgsqlCommand("""
            INSERT INTO telegram_community.notifications(id,chat_id,dedupe_key,kind,payload,state,created_at)
            VALUES (@id,777,@key,'wizard_reply','{"text":"old"}','sent',now()-interval '31 days')
            """,conn))
        {
            cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("key",id.ToString());await cmd.ExecuteNonQueryAsync();
        }
        var service=new TelegramPrivacyService(db,TimeProvider.System);
        await service.PruneAsync();
        await using(var cmd=new NpgsqlCommand("SELECT payload=jsonb_build_object() FROM telegram_community.notifications WHERE id=@id",conn))
        {
            cmd.Parameters.AddWithValue("id",id);That((bool)(await cmd.ExecuteScalarAsync())!,"Transient payload scrubbed");
        }
        Console.WriteLine("PASS TG10B: privacy command and bounded historical payload minimization.");
    }
}
