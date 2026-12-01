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
        using var rights=JsonDocument.Parse("""{"update_id":999998,"message":{"from":{"id":777,"is_bot":false},"chat":{"id":777,"type":"private"},"text":"/cancelladati"}}""");
        That(TelegramPrivateWizard.TryParse(rights.RootElement,out var request)&&request!.Action=="privacy_rights","Rights command");
        var old=Guid.NewGuid();var active=Guid.NewGuid();var pending=Guid.NewGuid();
        const long user=970015;
        async Task Exec(string sql)
        {
            await using var cmd=new NpgsqlCommand(sql,conn);
            cmd.Parameters.AddWithValue("old",old);cmd.Parameters.AddWithValue("active",active);cmd.Parameters.AddWithValue("pending",pending);cmd.Parameters.AddWithValue("user",user);
            await cmd.ExecuteNonQueryAsync();
        }
        await Exec("""
            INSERT INTO telegram_community.users(telegram_user_id,created_at) VALUES (@user,now()-interval '2 years');
            INSERT INTO telegram_community.matches(id,organizer_id,category,pricing_code,listino_id,price_per_player,starts_at,duration_minutes,deadline_at,status,updated_at)
            SELECT x.id,@user,'Adulti','test-retention',1,30,x.start,90,x.start-interval '24 hours',x.status,now()-interval '100 days'
            FROM (VALUES
                (@old,date_trunc('week',now() AT TIME ZONE 'Europe/Rome') AT TIME ZONE 'Europe/Rome'-interval '16 weeks'+interval '5 days 10 hours','expired'),
                (@active,date_trunc('week',now() AT TIME ZONE 'Europe/Rome') AT TIME ZONE 'Europe/Rome'+interval '12 days 10 hours','forming'),
                (@pending,date_trunc('week',now() AT TIME ZONE 'Europe/Rome') AT TIME ZONE 'Europe/Rome'-interval '16 weeks'+interval '5 days 10 hours','expired')
            ) AS x(id,start,status);
            INSERT INTO telegram_community.audit_log(match_id,actor_telegram_id,event_type,created_at)
            VALUES (@old,@user,'retention_test',now()-interval '100 days'),(@active,@user,'group_contact_off',now()-interval '200 days');
            INSERT INTO telegram_community.notifications(id,match_id,chat_id,dedupe_key,kind,payload)
            VALUES (gen_random_uuid(),@pending,@user,'tg15-retention-pending','wizard_reply','{}');
            """);
        await service.PruneHistoryAsync();
        await using(var cmd=new NpgsqlCommand("""
            SELECT NOT EXISTS(SELECT 1 FROM telegram_community.matches WHERE id=@old)
            AND EXISTS(SELECT 1 FROM telegram_community.matches WHERE id=@active)
            AND EXISTS(SELECT 1 FROM telegram_community.matches WHERE id=@pending)
            AND EXISTS(SELECT 1 FROM telegram_community.audit_log WHERE match_id IS NULL AND actor_telegram_id=@user AND event_type='retention_test')
            AND EXISTS(SELECT 1 FROM telegram_community.audit_log WHERE match_id=@active AND event_type='group_contact_off')
            """,conn))
        {
            cmd.Parameters.AddWithValue("old",old);cmd.Parameters.AddWithValue("active",active);cmd.Parameters.AddWithValue("pending",pending);cmd.Parameters.AddWithValue("user",user);
            That((bool)(await cmd.ExecuteScalarAsync())!,"Retention removes terminal history only and preserves pending delivery and contact refusal");
        }
        await Exec("""
            DELETE FROM telegram_community.notifications WHERE match_id=@pending;
            DELETE FROM telegram_community.audit_log WHERE actor_telegram_id=@user;
            DELETE FROM telegram_community.matches WHERE id IN (@old,@active,@pending);
            DELETE FROM telegram_community.users WHERE telegram_user_id=@user;
            """);
        await Exec("""
            INSERT INTO telegram_community.users(telegram_user_id,created_at)
            VALUES (970016,now()-interval '2 years'),(970017,now()-interval '2 years');
            INSERT INTO telegram_community.notifications(id,chat_id,dedupe_key,kind,payload,state,created_at,sent_at)
            VALUES (gen_random_uuid(),970016,'tg15-recent-account','wizard_reply','{}','sent',now()-interval '200 days',now()-interval '200 days'),
                   (gen_random_uuid(),970017,'tg15-inactive-account','wizard_reply','{}','sent',now()-interval '400 days',now()-interval '400 days');
            """);
        await service.PruneHistoryAsync();
        await using(var cmd=new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM telegram_community.users WHERE telegram_user_id=970016)
            AND EXISTS(SELECT 1 FROM telegram_community.notifications WHERE dedupe_key='tg15-recent-account')
            AND NOT EXISTS(SELECT 1 FROM telegram_community.users WHERE telegram_user_id=970017)
            """,conn))
            That((bool)(await cmd.ExecuteScalarAsync())!,"Twelve month private activity protection");
        await Exec("""
            DELETE FROM telegram_community.notifications WHERE chat_id IN (970016,970017);
            DELETE FROM telegram_community.users WHERE telegram_user_id IN (970016,970017);
            """);
        Console.WriteLine("PASS TG15: terminal retention, active protection, pending delivery and recent account protection.");
        Console.WriteLine("PASS TG10B: privacy command and bounded historical payload minimization.");
    }
}
