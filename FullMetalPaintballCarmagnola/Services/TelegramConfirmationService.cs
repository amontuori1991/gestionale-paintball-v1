using System.Text.Json;
using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Full_Metal_Paintball_Carmagnola.Services;

public sealed record TelegramConfirmationRequest(string ReferenceName,string? PhonePrefix,string? Phone,decimal Deposit,bool DepositConfirmed,string? PaymentMethod);
public sealed record TelegramConfirmationResult(string Code,int? BookingId=null);
public sealed class TelegramConfirmationService(TesseramentoDbContext db,TimeProvider clock)
{
    // Internal service only. Caller authorization must be enforced by TG08B.
    // Disabled until multi-field booking policy is integrated; no caller can create a booking through this service.
    public Task<TelegramConfirmationResult> ConfirmAsync(Guid match,TelegramConfirmationRequest request,long communityChat,long staffChat,CancellationToken ct=default)
        => Task.FromResult(new TelegramConfirmationResult("manual_booking_required"));

    private async Task<TelegramConfirmationResult> ConfirmLegacyAsync(Guid match,TelegramConfirmationRequest request,
        long communityChat,long staffChat,CancellationToken ct=default)
    {
        if(match==Guid.Empty||string.IsNullOrWhiteSpace(request.ReferenceName)||request.ReferenceName.Length>150||
            request.Phone?.Length>40||request.PhonePrefix?.Length>10||request.PaymentMethod?.Length>50||
            request.Deposit<0||request.Deposit>99999999m||
            (request.DepositConfirmed&&request.Deposit>0&&string.IsNullOrWhiteSpace(request.PaymentMethod))||
            communityChat>=0||staffChat>=0||communityChat==staffChat)return new("invalid");
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        var conn=(NpgsqlConnection)db.Database.GetDbConnection();
        var tr=(NpgsqlTransaction)tx.GetDbTransaction();
        // Table locks coordinate with ordinary PostgreSQL writes, even from legacy controllers.
        // Held only during confirmation, never during external network calls.
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE \"Partite\", \"CampoChiusure\" IN SHARE ROW EXCLUSIVE MODE",ct);
        string category,code,status;short listino;int count,duration;DateTimeOffset start;int? booking;decimal price;
        await using(var cmd=new NpgsqlCommand("""
            SELECT category,pricing_code,listino_id,active_count,duration_minutes,starts_at,status,booking_id,price_per_player
            FROM telegram_community.matches WHERE id=@m FOR UPDATE
            """,conn,tr))
        {
            cmd.Parameters.AddWithValue("m",match);
            await using var r=await cmd.ExecuteReaderAsync(ct);
            if(!await r.ReadAsync(ct))return new("missing");
            category=r.GetString(0);code=r.GetString(1);listino=r.GetInt16(2);count=r.GetInt32(3);duration=r.GetInt32(4);
            start=new(r.GetDateTime(5));status=r.GetString(6);booking=r.IsDBNull(7)?null:r.GetInt32(7);price=r.GetDecimal(8);
        }
        if(status=="confirmed"&&booking.HasValue)return new("already_confirmed",booking);
        if(status!="pending_staff"||count<8||count>16||start<=clock.GetUtcNow())return new("not_eligible");
        var validFormula=category switch
        {
            "Adulti"=>code switch
            {
                PricingEntryCodes.AdultStandard1Hour or PricingEntryCodes.AdultUnlimited1Hour=>duration==60,
                PricingEntryCodes.AdultStandard90Minutes or PricingEntryCodes.AdultUnlimited90Minutes=>duration==90,
                PricingEntryCodes.AdultStandard2Hours=>duration==120,_=>false
            },
            "Kids"=>code switch {PricingEntryCodes.Kids1Hour=>duration==60,PricingEntryCodes.Kids90Minutes=>duration==90,PricingEntryCodes.Kids2Hours=>duration==120,_=>false},
            _=>false
        };
        if(!validFormula)return new("formula_requires_review");
        // Verify frozen price/listino is still representable by the live catalog; no silent repricing.
        var catalog=await new PricingCatalogService(db).GetReadOnlyCatalogAsync(ct);
        var formula=TelegramAvailabilityService.BuildFormulas(catalog,category).SingleOrDefault(f=>f.Code==code);
        if(formula==null||formula.RequiresStaff||formula.ListinoId!=listino||formula.PricePerPlayer!=price||formula.DurationMinutes!=duration)
            return new("price_requires_review");
        var local=TimeZoneInfo.ConvertTime(start,TelegramAvailabilityService.RomeZone);
        var day=DateTime.SpecifyKind(local.Date,DateTimeKind.Utc);
        var end=day.AddDays(1);
        var bookings=await db.Partite.AsNoTracking().Where(p=>!p.IsDeleted&&p.Data>=day&&p.Data<end).ToListAsync(ct);
        var closures=await db.CampoChiusure.AsNoTracking().Where(c=>c.DataInizio<=day&&c.DataFine>=day).ToListAsync(ct);
        var availability=DisponibilitaCampoController.BuildGiorno(day,bookings,closures);
        if(!availability.IsAvailable(local.TimeOfDay,local.TimeOfDay.Add(TimeSpan.FromMinutes(duration))))
            return new("conflict");
        var partita=new Partita
        {
            Data=day,OraInizio=local.TimeOfDay,Durata=duration/60d,NumeroPartecipanti=count,
            Tipo=category,Listino=listino,Nazionalita="ITA",
            Riferimento=request.ReferenceName.Trim(),NomeRiferimento=request.ReferenceName.Trim(),
            PrefissoTelefonoRiferimento=request.PhonePrefix,TelefonoRiferimento=request.Phone,
            Caparra=request.Deposit,CaparraConfermata=request.DepositConfirmed,MetodoPagamentoCaparra=request.PaymentMethod,
            ColpiIllimitati=category=="Kids"||code is PricingEntryCodes.AdultUnlimited1Hour or PricingEntryCodes.AdultUnlimited90Minutes,
            Annotazioni="Proposta Community Telegram "+match.ToString("N")
        };
        db.Partite.Add(partita);
        try
        {
            await db.SaveChangesAsync(ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE telegram_community.matches SET status='confirmed',booking_id={partita.Id},updated_at=now() WHERE id={match}
                """,ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO telegram_community.audit_log(match_id,event_type) VALUES ({match},'staff_confirmed')
                """,ct);
            var payload=JsonSerializer.Serialize(new{matchId=match,participants=count,status="confirmed"});
            var recipients=new List<long>{communityChat,staffChat};
            await using(var cmd=new NpgsqlCommand("SELECT telegram_user_id FROM telegram_community.participants WHERE match_id=@m AND state='active'",conn,tr))
            {
                cmd.Parameters.AddWithValue("m",match);
                await using var r=await cmd.ExecuteReaderAsync(ct);
                while(await r.ReadAsync(ct))recipients.Add(r.GetInt64(0));
            }
            foreach(var chat in recipients.Distinct())
            {
                var key=$"confirmed:{match:N}:{chat}";
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO telegram_community.notifications(id,match_id,chat_id,dedupe_key,kind,payload)
                    VALUES ({Guid.NewGuid()},{match},{chat},{key},'proposal_confirmed',CAST({payload} AS jsonb))
                    ON CONFLICT(dedupe_key) DO NOTHING
                    """,ct);
            }
            await tx.CommitAsync(ct);
            return new("confirmed",partita.Id);
        }
        catch {db.Entry(partita).State=EntityState.Detached;throw;}
    }
}
