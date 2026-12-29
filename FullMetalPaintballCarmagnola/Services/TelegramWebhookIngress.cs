using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Full_Metal_Paintball_Carmagnola.Models;
using Microsoft.EntityFrameworkCore;

namespace Full_Metal_Paintball_Carmagnola.Services;

public sealed class TelegramWebhookSettings
{
    public bool Enabled { get; set; }
    public bool LegacyDeliveryTiming { get; set; }
    public bool EconomyIdle { get; set; }
    internal bool PlanIdle => AdaptiveIdle || EconomyIdle;
    public bool AdaptiveIdle { get; set; }
    public bool DeliveryEnabled { get; set; }
    public bool CanDeliver => IsReady && DeliveryEnabled && BotToken != null && System.Text.RegularExpressions.Regex.IsMatch(BotToken, @"^[0-9]+:[A-Za-z0-9_-]+$");
    public string? BotToken { get; set; }
    public string? CommunityInviteUrl { get; set; }
    public string? AdminUrl { get; set; }
    public string? SafeInviteUrl => Uri.TryCreate(CommunityInviteUrl,UriKind.Absolute,out var u) && u.Scheme=="https" && u.Host=="t.me" && (u.AbsolutePath.StartsWith("/+",StringComparison.Ordinal) || u.AbsolutePath.StartsWith("/joinchat/",StringComparison.Ordinal)) ? u.AbsoluteUri : null;
    public string? SafeAdminUrl => Uri.TryCreate(AdminUrl,UriKind.Absolute,out var u) && u.Scheme=="https" ? u.AbsoluteUri : null;
    public string? WebhookSecret { get; set; }
    public long CommunityChatId { get; set; }
    public long StaffChatId { get; set; }

    public bool IsReady => Enabled && IsValidSecret(WebhookSecret)
        && CommunityChatId < 0 && StaffChatId < 0 && CommunityChatId != StaffChatId;

    private static bool IsValidSecret(string? value) =>
        value is { Length: >= 32 and <= 256 } && value.All(c =>
            c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-');

    public bool Authenticate(string? supplied) =>
        IsReady && IsValidSecret(supplied) &&
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.ASCII.GetBytes(WebhookSecret!)),
            SHA256.HashData(Encoding.ASCII.GetBytes(supplied!)));
}

public enum TelegramIngressResult { Ignored, Recorded, Duplicate }

public sealed class TelegramWebhookIngress(TesseramentoDbContext db, TelegramPrivateWizard? wizard = null)
{
    public Task<bool> SchemaAvailableAsync(CancellationToken ct=default) => TelegramCommunitySchema.IsAvailableAsync(db,ct);

    // TG03 deliberately recognizes only /start in the two configured groups.
    // No raw messages or personal profile fields are persisted.
    public static bool TryReadStart(JsonElement root, TelegramWebhookSettings settings, out long updateId)
    {
        updateId = -1;
        if (!settings.IsReady || !TryLong(root, "update_id", out updateId) || updateId < 0 ||
            !TryProperty(root, "message", out var message) ||
            !TryProperty(message, "chat", out var chat) ||
            !TryLong(chat, "id", out var chatId) ||
            (chatId != settings.CommunityChatId && chatId != settings.StaffChatId) ||
            !TryProperty(chat, "type", out var type) || type.ValueKind != JsonValueKind.String ||
            type.GetString() is not ("group" or "supergroup") ||
            !TryProperty(message, "from", out var sender) ||
            !TryLong(sender, "id", out var senderId) || senderId <= 0 ||
            !TryProperty(sender, "is_bot", out var bot) || bot.ValueKind != JsonValueKind.False ||
            TryProperty(message, "sender_chat", out _) ||
            !TryProperty(message, "text", out var text) || text.ValueKind != JsonValueKind.String)
            return false;

        var command = text.GetString();
        return string.Equals(command, "/start@FullMetalPaintballBot", StringComparison.OrdinalIgnoreCase)
            || string.Equals(command, "/start", StringComparison.Ordinal);
    }

    private static bool TryProperty(JsonElement parent, string name, out JsonElement value)
    {
        value = default;
        return parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out value);
    }

    private static bool TryLong(JsonElement parent, string name, out long value)
    {
        value = default;
        return TryProperty(parent, name, out var item) && item.ValueKind == JsonValueKind.Number &&
            item.TryGetInt64(out value);
    }

    public async Task<TelegramIngressResult> RecordAsync(JsonElement root, TelegramWebhookSettings settings,
        CancellationToken cancellationToken = default)
    {
        if (wizard != null && TelegramPrivateWizard.TryParse(root, out var input))
            return await wizard.HandleAsync(input!, settings, cancellationToken);
        if (!TryReadStart(root, settings, out var updateId)) return TelegramIngressResult.Ignored;
        // Atomic insert; later handlers must place their domain effects and outbox in the same transaction.
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO telegram_community.processed_updates(update_id) VALUES ({updateId})
            ON CONFLICT (update_id) DO NOTHING
            """, cancellationToken);
        return inserted == 1 ? TelegramIngressResult.Recorded : TelegramIngressResult.Duplicate;
    }
}
