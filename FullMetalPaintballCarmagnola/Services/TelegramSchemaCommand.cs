using Full_Metal_Paintball_Carmagnola.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Full_Metal_Paintball_Carmagnola.Services;

public static class TelegramSchemaCommand
{
    // Require explicit target and acknowledgement; never fall back to appsettings.
    public static async Task<int> RunAsync()
    {
        var cs=Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection");
        var expected=Environment.GetEnvironmentVariable("Telegram__SchemaTargetDatabase");
        if(Environment.GetEnvironmentVariable("Telegram__SchemaInitializeConsent")!="INITIALIZE_TELEGRAM_SCHEMA" ||
            !string.Equals(Environment.GetEnvironmentVariable("Telegram__Enabled"),"false",StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Environment.GetEnvironmentVariable("Telegram__DeliveryEnabled"),"false",StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(cs)||string.IsNullOrWhiteSpace(expected))
        {
            Console.Error.WriteLine("Telegram initialization refused: explicit target, consent and disabled bot/delivery required.");
            return 2;
        }
        try
        {
            var parsed=new NpgsqlConnectionStringBuilder(cs);
            if(!string.Equals(parsed.Database,expected,StringComparison.Ordinal))
            {
                Console.Error.WriteLine("Telegram initialization refused: target database mismatch.");
                return 2;
            }
            var options=new DbContextOptionsBuilder<TesseramentoDbContext>().UseNpgsql(cs).Options;
            await using var db=new TesseramentoDbContext(options);
            await TelegramCommunitySchema.EnsureAsync(db);
            if(!await TelegramCommunitySchema.IsAvailableAsync(db))
            {
                Console.Error.WriteLine("Telegram schema readiness verification failed.");
                return 1;
            }
            Console.WriteLine($"Telegram schema version {TelegramCommunitySchema.CurrentVersion} ready. Bot remains disabled.");
            return 0;
        }
        catch(Exception)
        {
            // Connection strings and provider error details must never be printed.
            Console.Error.WriteLine("Telegram schema initialization failed. Inspect database permissions and schema compatibility.");
            return 1;
        }
    }
}
