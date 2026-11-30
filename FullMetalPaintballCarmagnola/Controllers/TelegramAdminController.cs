using System.Security.Claims;
using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Full_Metal_Paintball_Carmagnola.Controllers;

[Authorize(Roles = "Admin")]
public sealed class TelegramAdminController(TesseramentoDbContext db,TelegramConfirmationService confirmation,
    IOptions<TelegramWebhookSettings> options,TelegramBookingSyncService sync):Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        if(!options.Value.IsReady)return View(new TelegramAdminPage(false,[],0,0));
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var conn=(NpgsqlConnection)db.Database.GetDbConnection();
            await using(var check=new NpgsqlCommand("SELECT to_regclass('telegram_community.matches') IS NOT NULL AND to_regclass('telegram_community.notifications') IS NOT NULL",conn))
                if(!(bool)(await check.ExecuteScalarAsync(ct))!)return View(new TelegramAdminPage(false,[],0,0));
            List<TelegramAdminMatch> matches=[];
            await using(var cmd=new NpgsqlCommand("""
                SELECT id,category,pricing_code,starts_at,duration_minutes,price_per_player,active_count,capacity,CASE WHEN status='confirmed' AND booking_review_required THEN 'review' ELSE status END,booking_id,
                    (SELECT COALESCE(sum(quantity),0)::int FROM telegram_community.participants p WHERE p.match_id=m.id AND p.state='waiting')
                FROM telegram_community.matches m
                ORDER BY CASE WHEN status='pending_staff' THEN 0 WHEN status='forming' THEN 1 ELSE 2 END,starts_at DESC LIMIT 100
                """,conn))
            await using(var r=await cmd.ExecuteReaderAsync(ct))
                while(await r.ReadAsync(ct))matches.Add(new(r.GetGuid(0),r.GetString(1),r.GetString(2),new DateTimeOffset(r.GetDateTime(3)),r.GetInt32(4),r.GetDecimal(5),r.GetInt32(6),r.GetInt32(7),r.GetString(8),r.IsDBNull(9)?null:r.GetInt32(9),r.GetInt32(10)));
            int pending=0,failed=0;
            await using(var cmd=new NpgsqlCommand("SELECT count(*) FILTER(WHERE state IN ('pending','sending'))::int,count(*) FILTER(WHERE state='failed')::int FROM telegram_community.notifications",conn))
            await using(var r=await cmd.ExecuteReaderAsync(ct))
                if(await r.ReadAsync(ct)){pending=r.GetInt32(0);failed=r.GetInt32(1);}
            return View(new TelegramAdminPage(true,matches,pending,failed));
        }
        finally{await db.Database.CloseConnectionAsync();}
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Link(Guid matchId,int bookingId,CancellationToken ct)
    {
        var settings=options.Value;
        if(!settings.IsReady)return NotFound();
        var actor=User.FindFirstValue(ClaimTypes.NameIdentifier);
        if(string.IsNullOrWhiteSpace(actor))return Forbid();
        var result=await confirmation.LinkExistingAsync(matchId,bookingId,actor,settings.CommunityChatId,settings.StaffChatId,ct);
        TempData["TelegramAdminMessage"]=result.Code switch
        {
            "confirmed"=>"Prenotazione collegata. Notifiche accodate.",
            "already_confirmed"=>"Prenotazione già collegata.",
            "booking_mismatch"=>"La prenotazione non corrisponde alla proposta.",
            "booking_missing"=>"Prenotazione non trovata o eliminata.",
            "booking_conflict"=>"La prenotazione presenta un conflitto di orario.",
            "price_requires_review"=>"Listino o prezzo cambiato: verifica manuale necessaria.",
            "booking_already_linked" or "already_linked"=>"Prenotazione o proposta già associata.",
            _=>"Operazione non consentita nello stato attuale."
        };
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Restore(Guid matchId,CancellationToken ct)
    {
        var settings=options.Value;
        if(!settings.IsReady)return NotFound();
        var actor=User.FindFirstValue(ClaimTypes.NameIdentifier);
        if(string.IsNullOrWhiteSpace(actor))return Forbid();
        var result=await sync.RestoreAsync(matchId,actor,settings.CommunityChatId,settings.StaffChatId,ct);
        TempData["TelegramAdminMessage"]=result=="restored"?"Conferma ripristinata. Notifiche accodate.":"Ripristino non consentito: verifica che la prenotazione coincida con le condizioni originali e sia ancora futura.";
        return RedirectToAction(nameof(Index));
    }
}
