using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Microsoft.EntityFrameworkCore;
using Npgsql;

// Dedicated local disposable PostgreSQL only. Never read production configuration.
const string adminCs = "Host=127.0.0.1;Port=55439;Database=postgres;Username=bonus_tests;SSL Mode=Disable;Timeout=3;Pooling=false";
var name = "telegram_checks_" + Guid.NewGuid().ToString("N");
await using var admin = new NpgsqlConnection(adminCs);
await admin.OpenAsync();
await using (var create = new NpgsqlCommand($"CREATE DATABASE {name}", admin))
    await create.ExecuteNonQueryAsync();

try
{
    var cs = new NpgsqlConnectionStringBuilder(adminCs) { Database = name }.ConnectionString;
    var options = new DbContextOptionsBuilder<TesseramentoDbContext>().UseNpgsql(cs).Options;
    await using var db = new TesseramentoDbContext(options);
    if(await TelegramCommunitySchema.IsAvailableAsync(db))throw new Exception("Fresh database unexpectedly ready");
    // Run the real initialization command with a disposable DB, restoring process environment afterwards.
    var env=new Dictionary<string,string?>{
        ["ConnectionStrings__DefaultConnection"]=cs,
        ["Telegram__SchemaTargetDatabase"]=name,
        ["Telegram__SchemaInitializeConsent"]="INITIALIZE_TELEGRAM_SCHEMA",
        ["Telegram__Enabled"]="false",
        ["Telegram__DeliveryEnabled"]="false"};
    var previous=env.Keys.ToDictionary(k=>k,k=>Environment.GetEnvironmentVariable(k));
    try
    {
        foreach(var pair in env)Environment.SetEnvironmentVariable(pair.Key,pair.Value);
        Environment.SetEnvironmentVariable("Telegram__SchemaTargetDatabase","wrong_database");
        if(await TelegramSchemaCommand.RunAsync()!=2)throw new Exception("Wrong target accepted");
        Environment.SetEnvironmentVariable("Telegram__SchemaTargetDatabase",name);
        Environment.SetEnvironmentVariable("Telegram__Enabled","true");
        if(await TelegramSchemaCommand.RunAsync()!=2)throw new Exception("Enabled bot initialization accepted");
        Environment.SetEnvironmentVariable("Telegram__Enabled","false");
        if(await TelegramCommunitySchema.IsAvailableAsync(db))throw new Exception("Rejected command created schema");
        if(await TelegramSchemaCommand.RunAsync()!=0)throw new Exception("Explicit initialization failed");
        if(await TelegramSchemaCommand.RunAsync()!=0)throw new Exception("Initialization replay failed");
    }
    finally
    {
        foreach(var pair in previous)Environment.SetEnvironmentVariable(pair.Key,pair.Value);
    }
    await using var conn = new NpgsqlConnection(cs);
    await conn.OpenAsync();

    async Task Exec(string sql, NpgsqlConnection? target = null)
    {
        await using var cmd = new NpgsqlCommand(sql, target ?? conn);
        await cmd.ExecuteNonQueryAsync();
    }
    async Task<long> Count(string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }
    async Task Reject(string sql, string expected)
    {
        try { await Exec(sql); }
        catch (PostgresException ex) when (ex.SqlState == expected) { return; }
        throw new Exception("Expected PostgreSQL error " + expected);
    }
    void That(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }

    var match = Guid.NewGuid();
    var other = Guid.NewGuid();
    var m = $"'{match}'";
    var n = $"'{other}'";
    await Exec("INSERT INTO telegram_community.users(telegram_user_id) VALUES (1),(2),(3),(4)");
    string Match(string id, string category, string start, string deadline) =>
        $"""
        INSERT INTO telegram_community.matches
        (id, organizer_id, category, pricing_code, listino_id, price_per_player, starts_at, duration_minutes, deadline_at)
        VALUES ({id}, 1, '{category}', 'test', 2, 30, '{start}', 90, '{deadline}')
        """;
    await Exec(Match(m,"Adulti","2026-12-12 10:00+01","2026-12-11 10:00+01"));
    await Exec(Match(n,"Kids","2026-12-13 10:00+01","2026-12-12 10:00+01"));
    await Reject(Match($"'{Guid.NewGuid()}'","Adulti","2026-12-14 10:00+01","2026-12-13 10:00+01"),"23514");
    await Reject(Match($"'{Guid.NewGuid()}'","Other","2026-12-12 10:00+01","2026-12-11 10:00+01"),"23514");
    await Reject(Match($"'{Guid.NewGuid()}'","Adulti","2026-12-12 10:00+01","2026-12-11 11:00+01"),"23514");
    await Reject($"UPDATE telegram_community.matches SET status='confirmed' WHERE id={m}","23514");
    await Exec($"INSERT INTO telegram_community.participants(match_id,telegram_user_id,quantity,state) VALUES ({m},1,8,'active'),({m},2,8,'waiting')");
    await Reject($"INSERT INTO telegram_community.participants(match_id,telegram_user_id,quantity,state) VALUES ({m},1,1,'waiting')","23505");
    await Reject($"INSERT INTO telegram_community.participants(match_id,telegram_user_id,quantity,state) VALUES ({m},3,0,'active')","23514");
    await Exec($"UPDATE telegram_community.participants SET state='active' WHERE match_id={m} AND telegram_user_id=2");
    await Reject($"INSERT INTO telegram_community.participants(match_id,telegram_user_id,quantity,state) VALUES ({m},3,1,'active')","23514");
    That(await Count($"SELECT active_count FROM telegram_community.matches WHERE id={m}") == 16,"Capacity rollback");
    That(await Count($"SELECT count(*) FROM telegram_community.participants WHERE match_id={m}") == 2,"Overflow persisted");
    await Exec($"UPDATE telegram_community.participants SET state='withdrawn' WHERE match_id={m} AND telegram_user_id=2");
    await Exec($"UPDATE telegram_community.participants SET quantity=7 WHERE match_id={m} AND telegram_user_id=1");
    That(await Count($"SELECT active_count FROM telegram_community.matches WHERE id={m}") == 7,"Withdrawal/quantity");
    await Exec($"DELETE FROM telegram_community.participants WHERE match_id={m} AND telegram_user_id=1");
    That(await Count($"SELECT active_count FROM telegram_community.matches WHERE id={m}") == 0,"Deletion");

    // Competing insertions, each legal alone but exceeding capacity together.
    async Task<bool> Compete(long user)
    {
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        try { await Exec($"INSERT INTO telegram_community.participants(match_id,telegram_user_id,quantity,state) VALUES ({n},{user},10,'active')", c); return true; }
        catch (PostgresException ex) when (ex.SqlState == "23514") { return false; }
    }
    var outcomes = await Task.WhenAll(Compete(3), Compete(4));
    That(outcomes.Count(x => x) == 1,"Concurrent capacity");
    That(await Count($"SELECT active_count FROM telegram_community.matches WHERE id={n}") == 10,"Concurrent counter");
    That(await Count($"SELECT count(*) FROM telegram_community.participants WHERE match_id={n}") == 1,"Concurrent rollback");

    await Exec("INSERT INTO telegram_community.processed_updates(update_id) VALUES (123)");
    await Reject("INSERT INTO telegram_community.processed_updates(update_id) VALUES (123)","23505");
    await Exec($"INSERT INTO telegram_community.notifications(id,match_id,chat_id,dedupe_key,kind,payload) VALUES ('{Guid.NewGuid()}',{m},-100,'test-key','test','{{}}')");
    await Reject($"INSERT INTO telegram_community.notifications(id,match_id,chat_id,dedupe_key,kind,payload) VALUES ('{Guid.NewGuid()}',{m},-100,'test-key','test','{{}}')","23505");
    await TelegramCommunitySchema.EnsureAsync(db);
    That(await Count("SELECT count(*) FROM telegram_community.matches") == 2,"Schema replay lost records");
    That(await Count("SELECT count(*) FROM information_schema.tables WHERE table_schema='public'") == 0,"Unexpected public schema change");
    That(await Count("SELECT version FROM telegram_community.schema_version WHERE singleton")==TelegramCommunitySchema.CurrentVersion,"Version recorded");
    await Exec("UPDATE telegram_community.schema_version SET version=999");
    That(!await TelegramCommunitySchema.IsAvailableAsync(db),"Future schema not accepted");
    bool refused=false;
    try{await TelegramCommunitySchema.EnsureAsync(db);}
    catch(InvalidOperationException){refused=true;}
    That(refused,"Unsupported schema not overwritten");
    That(await Count("SELECT version FROM telegram_community.schema_version WHERE singleton")==999,"Version preserved");
    await Exec("UPDATE telegram_community.schema_version SET version=1");
    That(await TelegramCommunitySchema.IsAvailableAsync(db),"Supported version ready");
    Console.WriteLine("PASS TG11H3: explicit guarded initialization, idempotency, schema version and unsupported-version refusal.");
    await TelegramIngressChecks.Run(db, conn);
    await TelegramAvailabilityChecks.Run(db, conn);
    await TelegramProposalChecks.Run(db, conn);
    await TelegramPrivateWizardChecks.Run(db, conn);
    await TelegramContactLinksChecks.Run();
    await TelegramParticipationChecks.Run(db, conn);
    await TelegramExpiryChecks.Run(db, conn);
    await TelegramOutboxChecks.Run(db, conn);
    TelegramConfirmationChecks.Run();
    BookingSlotGuardChecks.Run();
    TelegramBookingLinkChecks.Run();
    TelegramAdminChecks.Run();
    TelegramBookingSyncChecks.Run();
    await TelegramModerationChecks.Run(db, conn);
    await TelegramPrivacyChecks.Run(db, conn);
    await TelegramCancellationChecks.Run(db, conn);
    await BookingSlotIntegrationChecks.Run(options);
    await BookingControllerChecks.Run(options);
    await TelegramBookingLifecycleChecks.Run(options);
    await TelegramBookingFailureChecks.Run(options);
    await TelegramAdminHttpChecks.Run(options);
    await TelegramModerationConcurrencyChecks.Run(options);
    await TelegramDispatcherConcurrencyChecks.Run(options);
    Console.WriteLine("PASS TG02: schema replay, isolation, weekend/category/deadline, duplicate/quantity/capacity guards, concurrent capacity, withdrawal and notification/update dedupe.");
}
finally
{
    await using var drop = new NpgsqlCommand($"DROP DATABASE {name} WITH (FORCE)", admin);
    await drop.ExecuteNonQueryAsync();
}
