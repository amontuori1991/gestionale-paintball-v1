using System.Text.Json;
using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Full_Metal_Paintball_Carmagnola.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Npgsql;

internal static class TelegramIngressChecks
{
    public static async Task Run(TesseramentoDbContext db, NpgsqlConnection conn)
    {
        var settings = new TelegramWebhookSettings
        {
            Enabled = true, WebhookSecret = new string('a', 48),
            CommunityChatId = -10001, StaffChatId = -10002
        };
        var ingress = new TelegramWebhookIngress(db);
        void That(bool value, string message) { if (!value) throw new Exception(message); }
        string Body(long update, long chat, string text = "/start@FullMetalPaintballBot", bool bot = false) =>
            JsonSerializer.Serialize(new { update_id = update, message = new {
                chat = new { id = chat, type = "supergroup" },
                from = new { id = 100L, is_bot = bot }, text } });
        async Task<int> Call(string body, string? secret, string contentType = "application/json")
        {
            var http = new DefaultHttpContext();
            http.Request.ContentType = contentType;
            http.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(body));
            if (secret != null) http.Request.Headers["X-Telegram-Bot-Api-Secret-Token"] = secret;
            var controller = new TelegramWebhookController(Options.Create(settings), ingress)
                { ControllerContext = new ControllerContext { HttpContext = http } };
            var result = await controller.Receive(default);
            return ((StatusCodeResult)result).StatusCode;
        }
        var secret = settings.WebhookSecret;
        settings.Enabled = false;
        That(await Call(Body(200,-10001),secret) == 404,"Disabled endpoint");
        settings.Enabled = true;
        That(await Call(Body(200,-10001),null) == 401,"Missing secret");
        That(await Call(Body(200,-10001),new string('b',48)) == 401,"Wrong secret");
        That(await Call(Body(200,-10001),secret,"text/plain") == 415,"Content type");
        That(await Call("{",secret) == 400,"Malformed JSON");
        That(await Call(Body(200,-99999),secret) == 200,"Ignore unknown group");
        That(await Call(Body(201,-10001,"hello"),secret) == 200,"Ignore conversation");
        That(await Call(Body(202,-10001,bot:true),secret) == 200,"Ignore bots");
        That(await Call(Body(203,-10001,"/start@OtherBot"),secret) == 200,"Ignore other command");
        That(await Call(Body(204,-10001),secret) == 200,"Community start");
        That(await Call(Body(204,-10001),secret) == 200,"Retry");
        That(await Call(Body(205,-10002),secret) == 200,"Staff start");
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM telegram_community.processed_updates WHERE update_id BETWEEN 200 AND 205",conn);
        That(Convert.ToInt64(await cmd.ExecuteScalarAsync()) == 2,"Only allowed commands recorded once");
        settings.StaffChatId = settings.CommunityChatId;
        That(await Call(Body(206,-10001),secret) == 404,"Invalid configuration");
        Console.WriteLine("PASS TG03: disabled, configuration, secret, malformed body, allowlist, minimal data and retry.");
    }
}
