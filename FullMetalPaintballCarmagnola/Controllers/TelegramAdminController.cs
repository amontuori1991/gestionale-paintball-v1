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
    IOptions<TelegramWebhookSettings> options,TelegramBookingSyncService sync,TelegramModerationService moderation,TelegramCancellationService cancellation,TelegramOutboxWakeup? wakeup=null):Controller
{
    private async Task<bool> SchemaAvailableAsync(CancellationToken ct)
        => options.Value.IsReady && await TelegramCommunitySchema.IsAvailableAsync(db,ct);

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct,bool reviewsOnly=false,int reviewPage=1)
    {
        if(!await SchemaAvailableAsync(ct))return View(new TelegramAdminPage(false,[],0,0));
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var conn=(NpgsqlConnection)db.Database.GetDbConnection();
            await using(var check=new NpgsqlCommand("SELECT to_regclass('telegram_community.matches') IS NOT NULL AND to_regclass('telegram_community.notifications') IS NOT NULL",conn))
                if(!(bool)(await check.ExecuteScalarAsync(ct))!)return View(new TelegramAdminPage(false,[],0,0));
            var page=reviewsOnly?Math.Max(1,reviewPage):1;
            ViewData["ReviewsOnly"]=reviewsOnly;
            ViewData["ReviewPage"]=page;
            List<TelegramAdminMatch> matches=[];
            await using(var cmd=new NpgsqlCommand("""
                SELECT id,category,pricing_code,starts_at,duration_minutes,price_per_player,active_count,capacity,CASE WHEN status='confirmed' AND booking_review_required THEN 'review' ELSE status END,booking_id,
                    (SELECT COALESCE(sum(quantity),0)::int FROM telegram_community.participants p WHERE p.match_id=m.id AND p.state='waiting'),listino_id
                FROM telegram_community.matches m
                WHERE NOT @reviews OR (status='confirmed' AND booking_review_required)
                ORDER BY CASE WHEN status='pending_staff' THEN 0 WHEN status='forming' THEN 1 ELSE 2 END,starts_at DESC,id
                LIMIT 101 OFFSET @offset
                """,conn))
            {
                cmd.Parameters.AddWithValue("reviews",reviewsOnly);
                cmd.Parameters.AddWithValue("offset",100L*(page-1));
                await using var r=await cmd.ExecuteReaderAsync(ct);
                while(await r.ReadAsync(ct))matches.Add(new(r.GetGuid(0),r.GetString(1),r.GetString(2),new DateTimeOffset(r.GetDateTime(3)),r.GetInt32(4),r.GetDecimal(5),r.GetInt32(6),r.GetInt32(7),r.GetString(8),r.IsDBNull(9)?null:r.GetInt32(9),r.GetInt32(10),r.GetInt16(11)));
                if(matches.Count>100)
                {
                    matches.RemoveAt(100);
                    ViewData["MoreReviews"]=reviewsOnly;
                }
            }
            var eligible=matches.Where(m=>m.Status=="pending_staff" && m.Start>DateTimeOffset.UtcNow).ToList();
            if(eligible.Count>0)
            {
                var days=eligible.Select(m=>DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(m.Start,TelegramAvailabilityService.RomeZone).Date,DateTimeKind.Utc)).Distinct().ToArray();
                var bookings=await db.Partite.AsNoTracking().Where(p=>!p.IsDeleted && days.Contains(p.Data.Date)).ToListAsync(ct);
                var linked=new HashSet<int>();
                await using(var cmd=new NpgsqlCommand("SELECT booking_id FROM telegram_community.matches WHERE booking_id IS NOT NULL",conn))
                await using(var reader=await cmd.ExecuteReaderAsync(ct))
                    while(await reader.ReadAsync(ct)) linked.Add(reader.GetInt32(0));
                for(int i=0;i<matches.Count;i++)
                {
                    var m=matches[i];
                    if(m.Status!="pending_staff")continue;
                    matches[i]=m with {Candidates=bookings.Where(p=>!linked.Contains(p.Id)&&TelegramConfirmationService.MatchesBooking(p,m.Category,m.Formula,m.ListinoId,m.Count,m.Duration,m.Start))
                        .Select(p=>new TelegramBookingCandidate(p.Id,p.NomeRiferimento??p.Riferimento??"Referente non indicato")).ToList()};
                }
            }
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
        if(!await SchemaAvailableAsync(ct))return NotFound();
        var actor=User.FindFirstValue(ClaimTypes.NameIdentifier);
        if(string.IsNullOrWhiteSpace(actor))return Forbid();
        using var watch=wakeup?.BeforeWrite(settings);
        var result=await confirmation.LinkExistingAsync(matchId,bookingId,actor,settings.CommunityChatId,settings.StaffChatId,ct);
        watch?.Finish(true);
        if(result.Code=="confirmed") wakeup?.Notify();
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
        if(!await SchemaAvailableAsync(ct))return NotFound();
        var actor=User.FindFirstValue(ClaimTypes.NameIdentifier);
        if(string.IsNullOrWhiteSpace(actor))return Forbid();
        using var watch=wakeup?.BeforeWrite(settings);
        var result=await sync.RestoreAsync(matchId,actor,settings.CommunityChatId,settings.StaffChatId,ct);
        watch?.Finish(true);
        if(result=="restored") wakeup?.Notify();
        TempData["TelegramAdminMessage"]=result=="restored"?"Conferma ripristinata. Notifiche accodate.":"Ripristino non consentito: verifica che la prenotazione coincida con le condizioni originali e sia ancora futura.";
        return RedirectToAction(nameof(Index));
    }

    [HttpGet]
    public async Task<IActionResult> Users(long? userId,CancellationToken ct)
    {
        if(!await SchemaAvailableAsync(ct))return NotFound();
        List<TelegramAdminUser> users=[];
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var conn=(NpgsqlConnection)db.Database.GetDbConnection();
            await using(var check=new NpgsqlCommand("SELECT to_regclass('telegram_community.users') IS NOT NULL",conn))
                if(!(bool)(await check.ExecuteScalarAsync(ct))!)return NotFound();
            await using var cmd=new NpgsqlCommand("""
                SELECT u.telegram_user_id,u.blocked,u.created_at,
                    (SELECT count(*)::int FROM telegram_community.participants p JOIN telegram_community.matches m ON m.id=p.match_id
                     WHERE p.telegram_user_id=u.telegram_user_id AND p.state IN ('active','waiting') AND m.status IN ('forming','pending_staff','confirmed'))
                FROM telegram_community.users u
                WHERE @id=0 OR u.telegram_user_id=@id
                ORDER BY u.blocked DESC,u.created_at DESC LIMIT 100
                """,conn);
            cmd.Parameters.AddWithValue("id",userId.GetValueOrDefault());
            await using var r=await cmd.ExecuteReaderAsync(ct);
            while(await r.ReadAsync(ct))users.Add(new(r.GetInt64(0),r.GetBoolean(1),new DateTimeOffset(r.GetDateTime(2)),r.GetInt32(3)));
            return View(users);
        }
        finally{await db.Database.CloseConnectionAsync();}
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SetBlocked(long userId,bool blocked,CancellationToken ct)
    {
        if(!await SchemaAvailableAsync(ct))return NotFound();
        var actor=User.FindFirstValue(ClaimTypes.NameIdentifier);
        if(string.IsNullOrWhiteSpace(actor))return Forbid();
        var result=await moderation.SetBlockedAsync(userId,blocked,actor,ct);
        TempData["TelegramModerationMessage"]=result switch
        {
            "updated"=>blocked?"Utente bloccato nel bot. Le adesioni già presenti restano da verificare.":"Utente riabilitato nel bot.",
            "unchanged"=>"Nessuna variazione necessaria.",
            _=>"Utente non trovato o operazione non valida."
        };
        return RedirectToAction(nameof(Users),new{userId});
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CancelProposal(Guid matchId,bool acknowledgeLinkedBooking,CancellationToken ct)
    {
        var settings=options.Value;
        if(!await SchemaAvailableAsync(ct))return NotFound();
        var actor=User.FindFirstValue(ClaimTypes.NameIdentifier);
        if(string.IsNullOrWhiteSpace(actor))return Forbid();
        using var watch=wakeup?.BeforeWrite(settings);
        var result=await cancellation.CancelAsync(matchId,actor,acknowledgeLinkedBooking,settings.CommunityChatId,settings.StaffChatId,ct);
        watch?.Finish(true);
        if(result=="cancelled") wakeup?.Notify();
        TempData["TelegramAdminMessage"]=result switch
        {
            "cancelled"=>"Proposta Telegram annullata. Nessuna prenotazione reale è stata modificata.",
            "already_cancelled"=>"Proposta già annullata.",
            "acknowledgement_required"=>"Conferma di aver compreso che la prenotazione reale rimane invariata.",
            _=>"Annullamento non consentito nello stato attuale."
        };
        return RedirectToAction(nameof(Index));
    }
}
