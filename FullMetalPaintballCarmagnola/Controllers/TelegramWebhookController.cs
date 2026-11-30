using System.Text.Json;
using Full_Metal_Paintball_Carmagnola.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Full_Metal_Paintball_Carmagnola.Controllers;

[AllowAnonymous]
[Route("api/telegram/webhook")]
public sealed class TelegramWebhookController(
    IOptions<TelegramWebhookSettings> options,
    TelegramWebhookIngress ingress) : ControllerBase
{
    [HttpPost]
    [IgnoreAntiforgeryToken]
    [RequestSizeLimit(65536)]
    public async Task<IActionResult> Receive(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (!settings.IsReady) return NotFound();
        if (!Request.Headers.TryGetValue("X-Telegram-Bot-Api-Secret-Token", out var values)
            || values.Count != 1 || !settings.Authenticate(values[0])) return Unauthorized();
        if (!Request.HasJsonContentType()) return StatusCode(415);

        try
        {
            using var json = await JsonDocument.ParseAsync(Request.Body,
                new JsonDocumentOptions { MaxDepth = 32 }, cancellationToken);
            // A temporary 503 preserves Telegram retry semantics; never acknowledge an unprocessed update.
            if(!await ingress.SchemaAvailableAsync(cancellationToken))return StatusCode(503);
            await ingress.RecordAsync(json.RootElement, settings, cancellationToken);
            return Ok();
        }
        catch (JsonException)
        {
            return BadRequest();
        }
    }
}
