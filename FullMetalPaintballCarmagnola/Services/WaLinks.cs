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
    public static string Membership(HttpRequest request,int id) => $"{Origin(request)}/Tesseramento?partitaId={id}";
    public static string Album(HttpRequest request,Guid token) => $"{Origin(request)}/Foto/Album/{token:N}";
    public static string Review(HttpRequest request) => Demo(request)
        ? "https://demo.invalid/recensione" : Controllers.FotoController.ReviewUrl;
}
