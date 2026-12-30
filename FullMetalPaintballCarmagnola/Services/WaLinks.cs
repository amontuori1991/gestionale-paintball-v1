namespace Full_Metal_Paintball_Carmagnola.Services;

// Host pubblico documentato in docs/accoglienza-clienti-whatsapp.md.
// Nessuna dipendenza da Host, Origin o X-Forwarded-Host della richiesta.
public static class WaLinks
{
    public const string Field = "Via Ceis 80, Carmagnola";
    public static bool Demo(HttpRequest request) =>
        request.HttpContext.RequestServices.GetRequiredService<IHostEnvironment>().IsEnvironment("Test");
    public static string Origin(HttpRequest request) => Demo(request)
        ? "https://demo.invalid" : "https://gestionale-paintball-v1.onrender.com";
    // Compose only. A communicated deadline cannot revoke a Satispay link.
    public static string? Satispay(string? shopId, decimal? amount, bool demo)
    {
        if (!Guid.TryParseExact(shopId, "D", out var shop) || shop == Guid.Empty ||
            amount is not > 0m || amount > long.MaxValue / 100m)
            return null;

        var cents = amount.Value * 100m;
        if (cents != decimal.Truncate(cents)) return null;
        var origin = demo ? "https://demo.invalid" : "https://www.satispay.com";
        return FormattableString.Invariant($"{origin}/app/pay/shops/{shop:D}?amount={(long)cents}");
    }

    public static string Membership(HttpRequest request,int id) => $"{Origin(request)}/Tesseramento?partitaId={id}";
    public static string Album(HttpRequest request,Guid token) => $"{Origin(request)}/Foto/Album/{token:N}";
    public static string Review(HttpRequest request) => Demo(request)
        ? "https://demo.invalid/recensione" : Controllers.FotoController.ReviewUrl;
}
