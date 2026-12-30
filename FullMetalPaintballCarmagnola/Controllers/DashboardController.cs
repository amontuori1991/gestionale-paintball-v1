using Full_Metal_Paintball_Carmagnola.Authorization;
using Full_Metal_Paintball_Carmagnola.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

[Authorize]
public class DashboardController : Controller
{
    private readonly UserManager<ApplicationUser> _userManager;

    public DashboardController(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<IActionResult> Index()
    {
        var user = await _userManager.GetUserAsync(User);
        if (user == null)
            return Challenge();

        ViewBag.FirstName = string.IsNullOrWhiteSpace(user.FirstName)
            ? User.Identity?.Name
            : user.FirstName;

        // Recupera il ruolo dell'utente
        var ruoli = await _userManager.GetRolesAsync(user);
        var permessiVisibili = await FeatureAccess.SectionsAsync(HttpContext, ruoli, AdminFeatures);
        var orderedFeatures = FeatureAccess.Order(permessiVisibili, ParseFeatureList(user.DashboardFeatureOrder));
        var hiddenFeatures = ParseFeatureSet(user.DashboardHiddenFeatures);
        var visibleDashboardFeatures = orderedFeatures
            .Where(feature => !hiddenFeatures.Contains(feature))
            .ToList();

        ViewBag.PermessiVisibili = orderedFeatures;
        ViewBag.DashboardFeaturesVisibili = visibleDashboardFeatures;

        return View();
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SalvaPreferenzeDashboard(List<string>? visibleFeatures, List<string>? featureOrder)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user == null)
            return Challenge();

        var ruoli = await _userManager.GetRolesAsync(user);
        var permessiVisibili = await FeatureAccess.SectionsAsync(HttpContext, ruoli, AdminFeatures);
        // A stale form cannot change a newly granted or currently unavailable section.
        var editable = permessiVisibili.Intersect(featureOrder ?? []).ToList();
        var orderedFeatures = FeatureAccess.Order(editable, featureOrder ?? []);
        var selected = (visibleFeatures ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hiddenFeatures = ParseFeatureSet(user.DashboardHiddenFeatures);
        hiddenFeatures.ExceptWith(editable);
        hiddenFeatures.UnionWith(editable.Where(f => !selected.Contains(f)));

        var previous = ParseFeatureList(user.DashboardFeatureOrder);
        for (int i = 0; i < previous.Count; i++)
            if (!orderedFeatures.Contains(previous[i], StringComparer.OrdinalIgnoreCase))
                orderedFeatures.Insert(Math.Min(i, orderedFeatures.Count), previous[i]);

        user.DashboardHiddenFeatures = JsonSerializer.Serialize(hiddenFeatures);
        user.DashboardFeatureOrder = JsonSerializer.Serialize(orderedFeatures);
        await _userManager.UpdateAsync(user);

        TempData["DashboardMessage"] = "Preferenze dashboard salvate.";
        return RedirectToAction(nameof(Index));
    }

    private static readonly string[] AdminFeatures = ["Profilo Azienda", "Crea Volantini", "Community Telegram"];

    private static HashSet<string> ParseFeatureSet(string? featuresJson)
    {
        return ParseFeatureList(featuresJson).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static List<string> ParseFeatureList(string? featuresJson)
    {
        if (string.IsNullOrWhiteSpace(featuresJson))
            return new List<string>();

        try
        {
            return JsonSerializer.Deserialize<List<string>>(featuresJson)?
                .Where(feature => !string.IsNullOrWhiteSpace(feature))
                .Select(feature => feature.Trim())
                .ToList()
                ?? new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }
}
