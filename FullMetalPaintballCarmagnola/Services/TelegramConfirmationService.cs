using System.Text.Json;
using Full_Metal_Paintball_Carmagnola.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Full_Metal_Paintball_Carmagnola.Services;

public sealed record TelegramConfirmationRequest(string ReferenceName,string? PhonePrefix,string? Phone,decimal Deposit,bool DepositConfirmed,string? PaymentMethod);
public sealed record TelegramConfirmationResult(string Code,int? BookingId=null);
public sealed class TelegramConfirmationService(TesseramentoDbContext db,TimeProvider clock)
{
    // Deliberately disabled: bookings are entered manually until the multi-field policy exists.
    public Task<TelegramConfirmationResult> ConfirmAsync(Guid match,TelegramConfirmationRequest request,long communityChat,long staffChat,CancellationToken ct=default)
        => Task.FromResult(new TelegramConfirmationResult("manual_booking_required"));

    public static bool MatchesBooking(Partita p,string category,string code,short listino,int count,int duration,DateTimeOffset start)
    {
        if(p.IsDeleted||p.Torneo||p.Caccia||p.CacciaDoppia||p.Listino!=listino||p.NumeroPartecipanti!=count||
            Math.Abs(p.Durata-duration/60d)>0.000001||!string.Equals(p.Tipo,category,StringComparison.OrdinalIgnoreCase))return false;
        var local=TimeZoneInfo.ConvertTime(start,TelegramAvailabilityService.RomeZone);
        if(p.Data.Date!=local.Date||p.OraInizio!=local.TimeOfDay)return false;
        return category switch
        {
            "Adulti"=>code switch
            {
                PricingEntryCodes.AdultStandard1Hour=>duration==60&&!p.ColpiIllimitati,
                PricingEntryCodes.AdultUnlimited1Hour=>duration==60&&p.ColpiIllimitati,
                PricingEntryCodes.AdultStandard90Minutes=>duration==90&&!p.ColpiIllimitati,
                PricingEntryCodes.AdultUnlimited90Minutes=>duration==90&&p.ColpiIllimitati,
                PricingEntryCodes.AdultStandard2Hours=>duration==120&&!p.ColpiIllimitati,
                _=>false
            },
            "Kids"=>code switch {PricingEntryCodes.Kids1Hour=>duration==60,PricingEntryCodes.Kids90Minutes=>duration==90,PricingEntryCodes.Kids2Hours=>duration==120,_=>false},
            _=>false
        };
    }

    // Only an authenticated staff caller may invoke this method. No booking row is inserted or changed.
    public async Task<TelegramConfirmationResult> LinkExistingAsync(Guid match,int bookingId,string staffActor,
        long communityChat,long staffChat,CancellationToken ct=default)
    {
        if(match==Guid.Empty||bookingId<=0||string.IsNullOrWhiteSpace(staffActor)||staffActor.Length>200||
            communityChat>=0||staffChat>=0||communityChat==staffChat)return new("invalid");
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        await BookingSlotGuard.LockAsync(db,ct);
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE \"CampoChiusure\" IN SHARE MODE",ct);
        var conn=(NpgsqlConnection)db.Database.GetDbConnection();
        var tr=(NpgsqlTransaction)tx.GetDbTransaction();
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
        if(status=="confirmed"&&booking.HasValue)return new(booking==bookingId?"already_confirmed":"already_linked",booking);
        if(status!="pending_staff"||count<8||count>16||start<=clock.GetUtcNow())return new("not_eligible");
        var existing=await db.Partite.AsNoTracking().SingleOrDefaultAsync(p=>p.Id==bookingId,ct);
        if(existing==null||existing.IsDeleted)return new("booking_missing");
        if(!MatchesBooking(existing,category,code,listino,count,duration,start))return new("booking_mismatch");
        var catalog=await new PricingCatalogService(db).GetReadOnlyCatalogAsync(ct);
        var formula=TelegramAvailabilityService.BuildFormulas(catalog,category).SingleOrDefault(f=>f.Code==code);
        if(formula==null||formula.RequiresStaff||formula.ListinoId!=listino||formula.PricePerPlayer!=price||formula.DurationMinutes!=duration)
            return new("price_requires_review");
        // The global booking table lock also serializes links to a given booking.
        await using(var cmd=new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM telegram_community.matches WHERE booking_id=@b)",conn,tr))
        {
            cmd.Parameters.AddWithValue("b",bookingId);
            if((bool)(await cmd.ExecuteScalarAsync(ct))!)return new("booking_already_linked");
        }
        var slotError=await BookingSlotGuard.CheckAsync(db,existing.Data,existing.OraInizio,existing.Durata,bookingId,ct);
        if(slotError!=null||await BookingSlotGuard.IsClosedAsync(db,existing.Data,existing.OraInizio,existing.Durata,ct))return new("booking_conflict");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE telegram_community.matches SET status='confirmed',booking_id={bookingId},updated_at=now() WHERE id={match}
            """,ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO telegram_community.audit_log(match_id,event_type,staff_actor) VALUES ({match},'staff_linked_booking',{staffActor})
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
        return new("confirmed",bookingId);
    }
}
