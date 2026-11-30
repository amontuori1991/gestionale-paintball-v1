using Full_Metal_Paintball_Carmagnola.Controllers;
using Full_Metal_Paintball_Carmagnola.Models;
using Microsoft.EntityFrameworkCore;

namespace Full_Metal_Paintball_Carmagnola.Services;

public sealed record TelegramGameFormula(string Code, string Label, string Category,
    short ListinoId, decimal PricePerPlayer, string IncludedShots, int? DurationMinutes,
    bool RequiresStaff);

public sealed record TelegramAvailableSlot(DateTimeOffset StartsAt, DateTimeOffset EndsAt);

public sealed class TelegramAvailabilityService(TesseramentoDbContext db,
    PricingCatalogService pricing, TimeProvider clock)
{
    public static TimeZoneInfo RomeZone
    {
        get
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById("Europe/Rome"); }
            catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById("W. Europe Standard Time"); }
        }
    }

    public async Task<IReadOnlyList<TelegramGameFormula>> GetFormulasAsync(string category,
        CancellationToken cancellationToken = default) =>
        BuildFormulas(await pricing.GetReadOnlyCatalogAsync(cancellationToken), category);

    public static IReadOnlyList<TelegramGameFormula> BuildFormulas(PricingCatalog catalog, string category)
    {
        var sections = category switch
        {
            "Adulti" => new[] { PricingSections.AdultsStandard, PricingSections.AdultsTournament },
            "Kids" => new[] { PricingSections.Kids, PricingSections.KidsTournament },
            _ => throw new ArgumentException("Unknown game category.", nameof(category))
        };
        var listino = catalog.GetCurrentListino().Id;
        var results = new List<TelegramGameFormula>();
        foreach (var section in sections)
        foreach (var item in catalog.GetSectionEntries(section))
        {
            var tournament = section is PricingSections.AdultsTournament or PricingSections.KidsTournament;
            var minutes = item.DurationHours * 60m;
            // Do not invent a duration for tournaments or malformed catalog entries.
            int? duration = minutes is >= 60 and <= 1440 && minutes.Value == decimal.Truncate(minutes.Value)
                ? (int)minutes.Value : null;
            results.Add(new(item.Code, item.Label, category, listino, item.GetPrice(listino),
                item.IncludedShots, tournament ? null : duration, tournament || duration == null));
        }
        return results;
    }

    // Only new community proposals use the T-24h creation cutoff.
    // Staff confirmation must recheck field occupancy separately at TG08.
    public async Task<IReadOnlyList<TelegramAvailableSlot>> GetProposalSlotsAsync(
        DateOnly date, string category, string pricingCode, CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, RomeZone).DateTime);
        if (date < today || date > today.AddMonths(6) || !IsWeekend(date)) return [];
        var formula = (await GetFormulasAsync(category, cancellationToken))
            .SingleOrDefault(f => f.Code == pricingCode && !f.RequiresStaff);
        if (formula?.DurationMinutes is not int duration) return [];

        return await GetSlotsForDurationAsync(date, duration, now, cancellationToken);
    }

    internal async Task<IReadOnlyList<TelegramAvailableSlot>> GetSlotsForDurationAsync(DateOnly date,
        int duration, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var day = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var next = day.AddDays(1);
        var bookings = await db.Partite.AsNoTracking()
            .Where(p => !p.IsDeleted && p.Data >= day && p.Data < next).ToListAsync(cancellationToken);
        var closures = await db.CampoChiusure.AsNoTracking()
            .Where(c => c.DataInizio <= day && c.DataFine >= day).ToListAsync(cancellationToken);
        return BuildProposalSlots(date, duration, now, bookings, closures);
    }

    public static bool IsWeekend(DateOnly date) => date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

    public static IReadOnlyList<TelegramAvailableSlot> BuildProposalSlots(DateOnly date,
        int durationMinutes, DateTimeOffset now, IReadOnlyList<Partita> bookings,
        IReadOnlyList<CampoChiusura> closures)
    {
        if (!IsWeekend(date) || durationMinutes is < 60 or > 1440) return [];
        var zone = RomeZone;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        if (date < today || date > today.AddMonths(6)) return [];

        var day = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var active = bookings.Where(p => !p.IsDeleted && p.Data.Date == day.Date).ToList();
        var availability = DisponibilitaCampoController.BuildGiorno(day, active, closures.ToList());
        if (availability.CampoChiuso) return [];
        var duration = TimeSpan.FromMinutes(durationMinutes);
        var slots = new List<TelegramAvailableSlot>();
        foreach (var free in availability.Fasce.Where(f => f.Prenotabile))
        {
            var start = TimeSpan.FromMinutes(Math.Ceiling(free.Inizio.TotalMinutes / 30) * 30);
            for (; start + duration <= free.Fine; start += TimeSpan.FromMinutes(30))
            {
                if (!availability.IsAvailable(start, start + duration)) continue;
                var localStart = date.ToDateTime(TimeOnly.MinValue).Add(start);
                var localEnd = localStart.Add(duration);
                if (zone.IsInvalidTime(localStart) || zone.IsInvalidTime(localEnd) ||
                    zone.IsAmbiguousTime(localStart) || zone.IsAmbiguousTime(localEnd)) continue;
                var startsAt = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localStart, zone));
                var endsAt = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localEnd, zone));
                if (startsAt <= now.AddHours(24)) continue;
                slots.Add(new(startsAt, endsAt));
            }
        }
        return slots;
    }
}
