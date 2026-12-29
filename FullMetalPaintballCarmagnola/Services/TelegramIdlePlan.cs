using Full_Metal_Paintball_Carmagnola.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static Full_Metal_Paintball_Carmagnola.Services.TelegramCommunityWorker;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("TelegramCommunity.Checks")]

namespace Full_Metal_Paintball_Carmagnola.Services;

// Scheduling hints only. The existing locked operations always decide eligibility.
// A due row left behind (lock contention, ordered predecessor, review or backlog)
// must not spin or sleep for the full recovery interval.
internal static class TelegramIdlePlan
{
    internal static TimeSpan Grid(DateTimeOffset now)
        => TimeSpan.FromTicks(Recovery.Ticks - now.UtcTicks % Recovery.Ticks);

    internal static Task<TimeSpan> DispatchAsync(TesseramentoDbContext db, TimeProvider clock, CancellationToken ct,
        bool economy=false)
        => ReadAsync(db, clock, DateTimeOffset.MaxValue, """
            SELECT CASE WHEN work.due IS NOT NULL THEN greatest(paused_until,work.due) END, true AS frequent, statement_timestamp()
            FROM telegram_community.delivery_control CROSS JOIN (SELECT least(
                (SELECT min(next_attempt_at) FROM telegram_community.notifications WHERE state='pending'),
                (SELECT min(lease_until) FROM telegram_community.notifications WHERE state='sending')
            ) AS due) work WHERE singleton
            """, ct, economy);

    internal static Task<TimeSpan> MaintenanceAsync(TesseramentoDbContext db, TimeProvider clock,
        DateTimeOffset retention, CancellationToken ct)
        => ReadAsync(db, clock, retention, """
            SELECT least(
                (SELECT min(CASE WHEN active_count<8 THEN least(deadline_at,starts_at) ELSE starts_at END)
                 FROM telegram_community.matches WHERE status IN ('forming','pending_staff')),
                (SELECT min(greatest(created_at,sent_at)) + interval '720 hours' + interval '1 microsecond'
                 FROM telegram_community.notifications
                 WHERE state IN ('sent','failed') AND payload<>jsonb_build_object()),
                (SELECT min(starts_at + duration_minutes * interval '1 minute')
                 FROM telegram_community.matches WHERE status='confirmed' AND NOT booking_review_required)
            ), EXISTS(SELECT 1 FROM telegram_community.matches WHERE status='confirmed')
            """, ct);

    private static async Task<TimeSpan> ReadAsync(TesseramentoDbContext db, TimeProvider clock,
        DateTimeOffset retention, string sql, CancellationToken ct, bool economy=false)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = new NpgsqlCommand(sql,(NpgsqlConnection)db.Database.GetDbConnection());
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return Legacy;
            // Delivery deadlines belong to the database clock. Maintenance keeps its application clock.
            var now = reader.FieldCount==3 ? reader.GetFieldValue<DateTimeOffset>(2) : clock.GetUtcNow();
            // Align both loops and replicas to UTC half-hours even after independent signals.
            var cap = Grid(now);
            if (!economy && reader.GetBoolean(1) && Legacy < cap) cap = Legacy;
            var due = now + cap;
            if (retention < due) due = retention;
            if (!reader.IsDBNull(0))
            {
                var next = reader.GetFieldValue<DateTimeOffset>(0);
                if (next < due) due = next;
            }
            return due <= now ? Legacy : TimeSpan.FromMilliseconds(Math.Ceiling((due-now).TotalMilliseconds));
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }
}
