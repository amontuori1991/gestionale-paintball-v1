using System.Data;
using System.Text.Json;
using Full_Metal_Paintball_Carmagnola.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Full_Metal_Paintball_Carmagnola.Services;

public sealed record TelegramProposalDraft(long UserId, Guid Revision, string Step,
    string? Category, string? PricingCode, short? ListinoId, decimal? PricePerPlayer,
    int? DurationMinutes, DateOnly? LocalDate, DateTimeOffset? StartsAt, int? Quantity,
    Guid? PublishedMatchId);

public sealed record TelegramProposalResult(string Code, TelegramProposalDraft? Draft = null, IReadOnlyList<TelegramAvailableSlot>? Slots = null);

public sealed class TelegramProposalService(TesseramentoDbContext db,
    TelegramAvailabilityService availability, TimeProvider clock)
{
    // Commands are structured server-side inputs, never raw SQL or user-supplied prices.
    // Future private-chat ingress must verify membership and bind userId to Telegram's authenticated sender.
    public async Task<TelegramProposalResult> ApplyAsync(long userId, Guid? revision, string action,
        string? value, long communityChatId, CancellationToken ct = default, bool useExistingTransaction = false, long? staffChatId = null, bool enableGroupContact = false)
    {
        if (userId <= 0 || communityChatId >= 0 || (staffChatId.HasValue && (staffChatId.Value >= 0 || staffChatId.Value == communityChatId))) return new("invalid");
        await using var owned = useExistingTransaction ? null : await db.Database.BeginTransactionAsync(ct);
        var tx = owned ?? db.Database.CurrentTransaction ?? throw new InvalidOperationException("Missing transaction");
        async Task Commit() { if (owned != null) await owned.CommitAsync(ct); }
        var conn = (NpgsqlConnection)db.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction)tx.GetDbTransaction();

        async Task<int> Execute(string sql, params (string Name, object? Value, NpgsqlDbType Type)[] args)
        {
            await using var cmd = new NpgsqlCommand(sql, conn, transaction);
            foreach (var a in args) cmd.Parameters.Add(new NpgsqlParameter(a.Name,a.Type){Value=a.Value??DBNull.Value});
            return await cmd.ExecuteNonQueryAsync(ct);
        }

        // Lock user before accessing draft. Competing commands for one user serialize.
        await Execute("INSERT INTO telegram_community.users(telegram_user_id) VALUES (@u) ON CONFLICT DO NOTHING",
            ("u",userId,NpgsqlDbType.Bigint));
        await using (var guard = new NpgsqlCommand("SELECT blocked FROM telegram_community.users WHERE telegram_user_id=@u FOR UPDATE",conn,transaction))
        {
            guard.Parameters.AddWithValue("u",userId);
            if ((bool)(await guard.ExecuteScalarAsync(ct))!) return new("blocked");
        }

        async Task<TelegramProposalDraft?> Load()
        {
            await using var cmd = new NpgsqlCommand("""
                SELECT revision,step,category,pricing_code,listino_id,price_per_player,duration_minutes,
                       local_date,starts_at,quantity,published_match_id
                FROM telegram_community.proposal_drafts WHERE telegram_user_id=@u
                """,conn,transaction);
            cmd.Parameters.AddWithValue("u",userId);
            await using var r=await cmd.ExecuteReaderAsync(ct);
            if(!await r.ReadAsync(ct)) return null;
            return new(userId,r.GetGuid(0),r.GetString(1),
                r.IsDBNull(2)?null:r.GetString(2),r.IsDBNull(3)?null:r.GetString(3),
                r.IsDBNull(4)?null:r.GetInt16(4),r.IsDBNull(5)?null:r.GetDecimal(5),
                r.IsDBNull(6)?null:r.GetInt32(6),r.IsDBNull(7)?null:r.GetFieldValue<DateOnly>(7),
                r.IsDBNull(8)?null:new DateTimeOffset(r.GetDateTime(8)),r.IsDBNull(9)?null:r.GetInt32(9),
                r.IsDBNull(10)?null:r.GetGuid(10));
        }

        var d=await Load();
        IReadOnlyList<TelegramAvailableSlot>? renderedSlots=null;
        if(action=="start")
        {
            if(d is not null && d.Step is not ("published" or "cancelled"))
            { await Commit(); return new("resume",d); }
            d=new(userId,Guid.NewGuid(),"category",null,null,null,null,null,null,null,null,null);
        }
        else
        {
            if(d is null) return new("missing");
            if(action=="resume") { await Commit(); return new("resume",d); }
            if(d.Step=="published" && action=="publish") { await Commit(); return new("published",d); }
            if(revision!=d.Revision) return new("stale",d);
            if(d.Step is "published" or "cancelled") return new("closed",d);
            switch(action)
            {
                case "cancel":
                    d=d with {Step="cancelled"}; break;
                case "category" when d.Step=="category" && value is "Adulti" or "Kids":
                    d=d with {Category=value,Step="formula"}; break;
                case "formula" when d.Step=="formula":
                {
                    var f=(await availability.GetFormulasAsync(d.Category!,ct)).SingleOrDefault(x=>x.Code==value && !x.RequiresStaff);
                    if(f is null || f.DurationMinutes is null) return new("invalid_formula",d);
                    d=d with {PricingCode=f.Code,ListinoId=f.ListinoId,PricePerPlayer=f.PricePerPlayer,
                        DurationMinutes=f.DurationMinutes,Step="date"}; break;
                }
                case "date" when d.Step=="date":
                {
                    if(!DateOnly.TryParseExact(value,"yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None,out var date)) return new("invalid_date",d);
                    var slots=await availability.GetProposalSlotsAsync(date,d.Category!,d.PricingCode!,ct);
                    if(slots.Count==0) return new("unavailable",d);
                    renderedSlots=slots;
                    d=d with {LocalDate=date,Step="slot"}; break;
                }
                case "slot" when d.Step=="slot":
                {
                    if(!long.TryParse(value,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var unix)
                        || unix<0 || unix>253402300799L) return new("invalid_slot",d);
                    var start=DateTimeOffset.FromUnixTimeSeconds(unix);
                    var slots=await availability.GetProposalSlotsAsync(d.LocalDate!.Value,d.Category!,d.PricingCode!,ct);
                    if(!slots.Any(x=>x.StartsAt==start)) return new("unavailable",d);
                    d=d with {StartsAt=start,Step="quantity"}; break;
                }
                case "quantity" when d.Step=="quantity":
                    if(!int.TryParse(value,out var quantity) || quantity is <1 or >16) return new("invalid_quantity",d);
                    d=d with {Quantity=quantity,Step="review"}; break;
                case "publish" when d.Step=="review":
                {
                    var f=(await availability.GetFormulasAsync(d.Category!,ct)).SingleOrDefault(x=>x.Code==d.PricingCode && !x.RequiresStaff);
                    if(f is null || f.DurationMinutes is null)
                    {
                        d=d with {Step="formula",PricingCode=null,ListinoId=null,PricePerPlayer=null,DurationMinutes=null,LocalDate=null,StartsAt=null,Quantity=null};
                        break;
                    }
                    if(f.ListinoId!=d.ListinoId || f.PricePerPlayer!=d.PricePerPlayer || f.DurationMinutes!=d.DurationMinutes)
                    {
                        // Require a new selection/review rather than silently accepting changed terms.
                        d=d with {Step="formula",PricingCode=null,ListinoId=null,PricePerPlayer=null,DurationMinutes=null,LocalDate=null,StartsAt=null,Quantity=null};
                        break;
                    }
                    var now=clock.GetUtcNow();
                    var slots=await availability.GetSlotsForDurationAsync(d.LocalDate!.Value,f.DurationMinutes.Value,now,ct);
                    if(!slots.Any(x=>x.StartsAt==d.StartsAt))
                    {
                        d=d with {Step="date",LocalDate=null,StartsAt=null,Quantity=null}; break;
                    }
                    var start=d.StartsAt!.Value;
                    await using(var overlap=new NpgsqlCommand("""
                        SELECT EXISTS(SELECT 1 FROM telegram_community.participants p
                        JOIN telegram_community.matches m ON m.id=p.match_id
                        WHERE p.telegram_user_id=@u AND p.state IN ('active','waiting')
                        AND m.status IN ('forming','pending_staff','confirmed')
                        AND m.starts_at<@end AND m.starts_at+make_interval(mins=>m.duration_minutes)>@start)
                        """,conn,transaction))
                    {
                        overlap.Parameters.AddWithValue("u",userId);
                        overlap.Parameters.AddWithValue("start",start);
                        overlap.Parameters.AddWithValue("end",start.AddMinutes(f.DurationMinutes.Value));
                        if((bool)(await overlap.ExecuteScalarAsync(ct))!) return new("duplicate_proposal",d);
                    }
                    // Identical open proposals by the same organizer are not recreated.
                    await using(var existing=new NpgsqlCommand("""
                        SELECT id FROM telegram_community.matches
                        WHERE organizer_id=@u AND category=@c AND pricing_code=@p AND starts_at=@s
                        AND status IN ('forming','pending_staff','confirmed') LIMIT 1
                        """,conn,transaction))
                    {
                        existing.Parameters.AddWithValue("u",userId);
                        existing.Parameters.AddWithValue("c",d.Category!);
                        existing.Parameters.AddWithValue("p",d.PricingCode!);
                        existing.Parameters.AddWithValue("s",start);
                        if(await existing.ExecuteScalarAsync(ct) is Guid)
                            return new("duplicate_proposal",d);
                    }
                    var id=Guid.NewGuid();
                    var status=d.Quantity>=8?"pending_staff":"forming";
                    await Execute("""
                        INSERT INTO telegram_community.matches
                        (id,organizer_id,category,pricing_code,listino_id,price_per_player,starts_at,duration_minutes,deadline_at,status)
                        VALUES (@id,@u,@cat,@code,@list,@price,@start,@duration,@deadline,@status)
                        """,("id",id,NpgsqlDbType.Uuid),("u",userId,NpgsqlDbType.Bigint),
                        ("cat",d.Category,NpgsqlDbType.Text),("code",d.PricingCode,NpgsqlDbType.Text),
                        ("list",d.ListinoId,NpgsqlDbType.Smallint),("price",d.PricePerPlayer,NpgsqlDbType.Numeric),
                        ("start",start,NpgsqlDbType.TimestampTz),("duration",d.DurationMinutes,NpgsqlDbType.Integer),
                        ("deadline",start.AddHours(-24),NpgsqlDbType.TimestampTz),("status",status,NpgsqlDbType.Text));
                    await Execute("""
                        INSERT INTO telegram_community.participants(match_id,telegram_user_id,quantity,state)
                        VALUES (@id,@u,@q,'active')
                        """,("id",id,NpgsqlDbType.Uuid),("u",userId,NpgsqlDbType.Bigint),("q",d.Quantity,NpgsqlDbType.Integer));
                    await Execute("""
                        INSERT INTO telegram_community.audit_log(match_id,actor_telegram_id,event_type)
                        VALUES (@id,@u,'proposal_created')
                        """,("id",id,NpgsqlDbType.Uuid),("u",userId,NpgsqlDbType.Bigint));
                    var payload=JsonSerializer.Serialize(new{matchId=id,category=d.Category,formulaCode=d.PricingCode,
                        startsAt=start,durationMinutes=d.DurationMinutes,pricePerPlayer=d.PricePerPlayer,
                        participants=d.Quantity,capacity=16,status});
                    await Execute("""
                        INSERT INTO telegram_community.notifications(id,match_id,chat_id,dedupe_key,kind,payload)
                        VALUES (@nid,@id,@chat,@key,'proposal_created',@payload)
                        """,("nid",Guid.NewGuid(),NpgsqlDbType.Uuid),("id",id,NpgsqlDbType.Uuid),
                        ("chat",communityChatId,NpgsqlDbType.Bigint),("key",$"proposal-created:{id}",NpgsqlDbType.Text),
                        ("payload",payload,NpgsqlDbType.Jsonb));
                    if(status=="pending_staff" && staffChatId.HasValue)
                        await Execute("""
                            INSERT INTO telegram_community.notifications(id,match_id,chat_id,dedupe_key,kind,payload)
                            VALUES (@nid,@id,@chat,@key,'threshold_changed',@payload)
                            ON CONFLICT(dedupe_key) DO NOTHING
                            """,("nid",Guid.NewGuid(),NpgsqlDbType.Uuid),("id",id,NpgsqlDbType.Uuid),
                            ("chat",staffChatId.Value,NpgsqlDbType.Bigint),("key",$"initial-threshold:{id}",NpgsqlDbType.Text),
                            ("payload",payload,NpgsqlDbType.Jsonb));
                    if(enableGroupContact) await TelegramGroupContacts.EnableOnConfirmationAsync(db,id,userId,ct);
                    d=d with {Step="published",PublishedMatchId=id}; break;
                }
                default: return new("invalid_step",d);
            }
            d=d with {Revision=Guid.NewGuid()};
        }
        await Execute("""
            INSERT INTO telegram_community.proposal_drafts
            (telegram_user_id,revision,step,category,pricing_code,listino_id,price_per_player,duration_minutes,local_date,starts_at,quantity,published_match_id)
            VALUES (@u,@r,@step,@cat,@code,@list,@price,@dur,@date,@start,@q,@mid)
            ON CONFLICT (telegram_user_id) DO UPDATE SET revision=EXCLUDED.revision,step=EXCLUDED.step,
                category=EXCLUDED.category,pricing_code=EXCLUDED.pricing_code,listino_id=EXCLUDED.listino_id,
                price_per_player=EXCLUDED.price_per_player,duration_minutes=EXCLUDED.duration_minutes,
                local_date=EXCLUDED.local_date,starts_at=EXCLUDED.starts_at,quantity=EXCLUDED.quantity,
                published_match_id=EXCLUDED.published_match_id,updated_at=now()
            """,("u",userId,NpgsqlDbType.Bigint),("r",d.Revision,NpgsqlDbType.Uuid),("step",d.Step,NpgsqlDbType.Text),
            ("cat",d.Category,NpgsqlDbType.Text),("code",d.PricingCode,NpgsqlDbType.Text),("list",d.ListinoId,NpgsqlDbType.Smallint),
            ("price",d.PricePerPlayer,NpgsqlDbType.Numeric),("dur",d.DurationMinutes,NpgsqlDbType.Integer),
            ("date",d.LocalDate,NpgsqlDbType.Date),("start",d.StartsAt,NpgsqlDbType.TimestampTz),
            ("q",d.Quantity,NpgsqlDbType.Integer),("mid",d.PublishedMatchId,NpgsqlDbType.Uuid));
        await Commit();
        return new(d.Step=="published"?"published":action=="publish"?"recheck_required":"ok",d,renderedSlots);
    }
}
