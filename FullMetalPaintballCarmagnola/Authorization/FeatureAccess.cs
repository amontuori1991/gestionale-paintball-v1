using System.Security.Claims;
using Full_Metal_Paintball_Carmagnola.Helpers;
using Full_Metal_Paintball_Carmagnola.Models;
using Microsoft.EntityFrameworkCore;

namespace Full_Metal_Paintball_Carmagnola.Authorization;

public static class FeatureAccess
{
    // One snapshot per role and HTTP request. A new request always sees revocations.
    internal static async Task<List<RolePermission>> PermissionsAsync(HttpContext http, string role)
    {
        var key = (typeof(FeatureAccess), role);
        if (http.Items[key] is List<RolePermission> cached) return cached;
        var db = http.RequestServices.GetRequiredService<TesseramentoDbContext>();
        var permissions = await db.RolePermissions.AsNoTracking()
            .Where(p => p.RoleName == role).ToListAsync(http.RequestAborted);
        http.Items[key] = permissions;
        return permissions;
    }

    public static async Task<bool> CanOpenCenterAsync(HttpContext http)
    {
        // Match the role used by the Prenotazioni policy, independent of dashboard preferences.
        var role = http.User.FindFirstValue(ClaimTypes.Role);
        if (http.User.Identity?.IsAuthenticated != true || role == null ||
            !http.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>("WA1:Enabled"))
            return false;

        var permissions = await PermissionsAsync(http, role);
        return permissions.FirstOrDefault(p => p.FeatureName == "Prenotazioni")?.IsAllowed == true
            && !permissions.Any(p => p.FeatureName == Features.Centro && !p.IsAllowed);
    }

    public static async Task<List<string>> SectionsAsync(HttpContext http, IList<string> roles,
        string[]? adminFeatures = null)
    {
        adminFeatures ??= [];
        var sections = roles.Contains("Admin")
            ? Features.AllFeatures.Concat(adminFeatures).Distinct().ToList()
            : (await PermissionsAsync(http, roles.FirstOrDefault() ?? "Nessuno"))
                .Where(p => p.IsAllowed && !adminFeatures.Contains(p.FeatureName))
                .Select(p => p.FeatureName).ToList();

        if (roles.Contains("Staff") && !sections.Contains("Torneo")) sections.Add("Torneo");
        sections.RemoveAll(f => string.Equals(f, Features.Centro, StringComparison.OrdinalIgnoreCase));
        if (await CanOpenCenterAsync(http)) sections.Add(Features.Centro);
        return sections;
    }

    public static List<string> Order(List<string> available, List<string> saved)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var ordered = saved.Where(f => available.Contains(f, comparer)).Distinct(comparer).ToList();
        bool placeCenter = available.Contains(Features.Centro) && !ordered.Contains(Features.Centro, comparer);
        ordered.AddRange(available.Except(ordered, comparer).ToArray());
        if (placeCenter)
        {
            ordered.Remove(Features.Centro);
            ordered.Insert(ordered.IndexOf("Prenotazioni") + 1, Features.Centro);
        }
        return ordered;
    }
}
