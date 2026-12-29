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
    TelegramWebhookIngress ingress, TelegramOutboxWakeup? wakeup=null, ILogger<TelegramWebhookController>? logger=null) : ControllerBase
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
            var started=System.Diagnostics.Stopwatch.StartNew();
            if(!await ingress.SchemaAvailableAsync(cancellationToken))return StatusCode(503);
            var schemaMs=started.ElapsedMilliseconds;
            using var watch=wakeup?.BeforeWrite(settings);
            var result=await ingress.RecordAsync(json.RootElement, settings, cancellationToken);
            if(result is TelegramIngressResult.Recorded or TelegramIngressResult.Duplicate)
            {
                // A previous instance may have committed but died before signalling.
                // Only known read-only navigation can skip deadline recalculation.
                bool navigation=TelegramPrivateWizard.TryParse(json.RootElement,out var input) &&
                    input!.Action is "menu" or "help" or "privacy" or "privacy_rights" or "privacy_retention"
                        or "browse" or "mine";
                watch?.Finish(!navigation);
                if(navigation)
                    wakeup?.NotifyDispatch();
                else
                    wakeup?.Notify();
            }
            logger?.LogInformation("Telegram ingress: schema {SchemaMs} ms, processing {ProcessMs} ms, total {ElapsedMs} ms ({Result})",schemaMs,started.ElapsedMilliseconds-schemaMs,started.ElapsedMilliseconds,result);
            return Ok();
        }
        catch (JsonException)
        {
            return BadRequest();
        }
    }
}
