using System.Text.Json;
using System.Text.RegularExpressions;
using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SkiaSharp;

namespace Full_Metal_Paintball_Carmagnola.Controllers;

[Authorize(Roles = "Admin,Staff"), Authorize(Policy = "Buoni regalo")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class BuoniRegaloController(TesseramentoDbContext db, CompanyProfileService profiles, GiftVoucherRenderer renderer, PricingCatalogService pricing) : Controller
{
    private const string SignatureKey = "GiftVoucherSignatureV1";
    private string Actor => User.Identity?.Name ?? "Operatore";

    public async Task<IActionResult> Index(string? q, string? stato, int page = 1)
    {
        var query = db.GiftVouchers.AsNoTracking();
        q = q?.Trim();
        if (!string.IsNullOrEmpty(q)) query = db.GiftVouchers.FromSqlInterpolated($"""
            SELECT * FROM "GiftVouchers"
            WHERE strpos(lower("Code"), lower({q})) > 0
               OR strpos(lower("Payload"::jsonb ->> 'Recipient'), lower({q})) > 0
               OR strpos(lower("Payload"::jsonb ->> 'Buyer'), lower({q})) > 0
            """).AsNoTracking();
        var today = GiftVoucher.Today;
        query = stato switch
        {
            "Disponibile" => query.Where(v => !v.Cancelled && !v.Redeemed && v.Paid && v.ExpiresOn >= today && v.IssuedOn <= today),
            "Da pagare" => query.Where(v => !v.Cancelled && !v.Redeemed && !v.Paid && v.ExpiresOn >= today),
            "Scaduto" => query.Where(v => !v.Cancelled && !v.Redeemed && v.ExpiresOn < today),
            "Riscattato" => query.Where(v => v.Redeemed),
            "Annullato" => query.Where(v => v.Cancelled),
            _ => query
        };
        page = Math.Clamp(page, 1, 100000);
        ViewBag.Query = q; ViewBag.Stato = stato; ViewBag.Page = page;
        ViewBag.HasNext = await query.CountAsync() > page * 40;
        ViewBag.HasSignature = await db.AppSettings.AnyAsync(s => s.Key == SignatureKey);
        return View(await query.OrderByDescending(v => v.IssuedOn).ThenBy(v => v.Code).Skip((page - 1) * 40).Take(40).ToListAsync());
    }

    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Duplica(Guid id)
    {
        var row = await db.GiftVouchers.AsNoTracking().SingleOrDefaultAsync(v => v.Id == id);
        if (row == null) return NotFound();
        await PreparePricing(null);
        return View("Crea", row.Details.Duplicate());
    }

    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Crea(Guid? id)
    {
        if (id == null) { await PreparePricing(null); return View(new GiftVoucherInput()); }
        var row = await db.GiftVouchers.FindAsync(id.Value);
        if (row == null) return NotFound();
        if (row.Redeemed || row.Cancelled) return Conflict("Non puoi modificare un buono riscattato o annullato.");
        ViewBag.Id = row.Id; ViewBag.Version = row.Version;
        await PreparePricing(row.Details);
        return View(row.Details);
    }

    [HttpPost, Authorize(Roles = "Admin"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Crea(GiftVoucherInput model, Guid? id, int version = 0)
    {
        var existing = id.HasValue ? await db.GiftVouchers.FindAsync(id.Value) : null;
        if (id.HasValue && existing == null) return NotFound();
        if (existing != null && (existing.Version != version || existing.Redeemed || existing.Cancelled)) return Conflict("Il buono e' cambiato. Riapri la scheda.");
        var previous = existing?.Details;
        ModelState.Remove(nameof(model.Phone));
        if (model.Phone != null && VoucherPhone.ChatUrl(model.Phone) == null)
            ModelState.AddModelError(nameof(model.Phone), "Inserisci un telefono valido con prefisso internazionale.");
        var catalog = await PreparePricing(previous);
        // Never trust a submitted price or price snapshot for a package.
        ModelState.Remove(nameof(model.Amount));
        model.PricingSnapshot = null;
        if (model.Mode == "amount")
        {
            foreach (var key in new[] { "Type", "People", "Duration", "Unlimited", "Rabbit", "Extras" }) ModelState.Remove(key);
            model.Type = "Adulti"; model.People = 1; model.Duration = "1"; model.Unlimited = false; model.Rabbit = 0; model.Extras = null;
            model.ShowAmount = true;
            var rawAmount = Request.Form[nameof(model.Amount)].ToString().Trim().Replace(',', '.');
            if (!decimal.TryParse(rawAmount, System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture, out var amount) || amount <= 0 || amount > 100000 || decimal.Round(amount, 2) != amount)
                ModelState.AddModelError(nameof(model.Amount), "Inserisci un importo tra 0,01 e 100.000 euro, con massimo due decimali e senza separatore delle migliaia.");
            else model.Amount = amount;
        }
        else if (model.Mode == "package")
        {
            if (model.Type == "Kids") model.Unlimited = true;
            if (previous is { PricingSnapshot: null } && GiftVoucherPricing.SamePackage(model, previous))
                model.Amount = previous.Amount; // Preserve legacy vouchers until their package is changed.
            else
            {
                model.PricingSnapshot = catalog;
                var total = GiftVoucherPricing.Calculate(model, catalog);
                if (!total.HasValue || total <= 0 || total > 100000) ModelState.AddModelError(nameof(model.Amount), "Pacchetto non disponibile nel listino o importo non valido.");
                else model.Amount = total.Value;
            }
        }
        if (model.IssuedOn.Year < 2000 || model.IssuedOn > GiftVoucher.Today)
            ModelState.AddModelError(nameof(model.IssuedOn), "La data deve essere dal 2000 a oggi.");
        var company = await profiles.GetAsync();
        if (string.IsNullOrWhiteSpace(company.Name)) ModelState.AddModelError("", "Compila prima il Profilo Azienda.");
        var signature = await db.AppSettings.Where(s => s.Key == SignatureKey).Select(s => s.Value).SingleOrDefaultAsync();
        if (signature == null) ModelState.AddModelError("", "Carica prima la firma dalla pagina Buoni regalo.");
        if (!ModelState.IsValid) { ViewBag.Id = id; ViewBag.Version = version; return View(model); }
        GiftVoucher row;
        if (existing != null)
        {
            row = existing;
            if (row.Paid && (row.Details.Amount != model.Amount || row.Details.Mode != model.Mode))
            {
                ModelState.AddModelError(nameof(model.Amount), "Tipo e valore di un buono pagato non possono essere modificati. Annulla il buono ed emettine uno nuovo.");
                ViewBag.Id = id; ViewBag.Version = version;
                return View(model);
            }
            row.Record(Actor, "Modifica", "Dati precedenti: " + row.Payload);
        }
        else
        {
            row = new(); db.GiftVouchers.Add(row);
            row.CompanyJson = JsonSerializer.Serialize(company);
            row.Record(Actor, "Emissione");
        }
        if (model.Type == "Kids") model.Unlimited = true;
        row.Payload = JsonSerializer.Serialize(model);
        row.IssuedOn = model.IssuedOn;
        row.ExpiresOn = model.IssuedOn.AddYears(1);
        try { renderer.Render(row, Convert.FromBase64String(signature!), "preview"); }
        catch (InvalidDataException)
        {
            ModelState.AddModelError("", "Testi troppo lunghi per il buono: accorcia i testi o i dati del Profilo Azienda.");
            ViewBag.Id = id; ViewBag.Version = version;
            return View(model);
        }
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) { return Conflict("Modifica contemporanea: ricarica la scheda."); }
        return RedirectToAction(nameof(Dettaglio), new { id = row.Id });
    }

    [HttpPost, Authorize(Roles = "Admin"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Tema(Guid id, int version, string theme)
    {
        if (theme is not ("classico" or "compleanno" or "natale" or "valentino" or "ricorrenza")) return BadRequest("Tema non valido.");
        var row = await db.GiftVouchers.FindAsync(id);
        if (row == null) return NotFound();
        if (row.Version != version) return Conflict("Il buono e' cambiato. Ricarica la scheda.");
        var details = row.Details;
        var oldTheme = details.Theme;
        details.Theme = theme;
        row.Payload = JsonSerializer.Serialize(details);
        var signature = await db.AppSettings.Where(s => s.Key == SignatureKey).Select(s => s.Value).SingleOrDefaultAsync();
        if (signature == null) return Conflict("Carica prima la firma aziendale.");
        try { renderer.Render(row, Convert.FromBase64String(signature), "preview"); }
        catch (InvalidDataException)
        {
            TempData["VoucherMessage"] = "Testi troppo lunghi per questo tema. Accorciali o scegli un altro tema.";
            return RedirectToAction(nameof(Dettaglio), new { id });
        }
        row.Record(Actor, "Cambio tema", $"{oldTheme} -> {theme}");
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) { return Conflict("Modifica contemporanea: ricarica la scheda."); }
        TempData["VoucherMessage"] = "Tema aggiornato. Scarica nuovamente il PDF o il JPG: i file gia' inviati non cambiano.";
        return RedirectToAction(nameof(Dettaglio), new { id });
    }

    private async Task<PricingCatalog> PreparePricing(GiftVoucherInput? previous)
    {
        var catalog = previous?.PricingSnapshot ?? await pricing.GetCatalogAsync();
        ViewBag.VoucherPrices = GiftVoucherPricing.Prices(catalog);
        ViewBag.PriceName = catalog.GetCurrentListino().Name;
        ViewBag.LegacyPackage = previous is { Mode: "package", PricingSnapshot: null } ? previous : null;
        ViewBag.FrozenPrices = previous?.PricingSnapshot != null;
        return catalog;
    }

    public async Task<IActionResult> Dettaglio(Guid id)
    {
        var row = await db.GiftVouchers.AsNoTracking().SingleOrDefaultAsync(v => v.Id == id);
        if (row == null) return NotFound();
        var m = row.Details;
        ViewBag.ChatUrl = VoucherPhone.ChatUrl(m.Phone);
        var phone = Regex.Replace(m.Phone ?? "", "[^0-9]", "");
        if (phone.Length > 0)
        {
            var message = $"Ciao {m.Buyer}, ecco le coordinate per il pagamento del buono regalo.\n\nIban paintball\nIT82Q0883330262000160100706\n\nBIC/SWIFT\nCCRT IT 2T CSS\n\nIntestato a: ASSOCIAZIONE FULL METAL PAINTBALL CARMAGNOLA\n\nImporto: {m.Amount:0.00} euro\nCausale: Buono regalo {row.Code}\n\nMi alleghi qui la ricevuta del pagamento appena eseguito? Il buono sara' attivato dopo la verifica del pagamento. Grazie!";
            ViewBag.PaymentUrl = "https://wa.me/" + phone + "?text=" + Uri.EscapeDataString(message);
        }
        return View(row);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Stato(Guid id, int version, string operation, string? reason, bool returnToList = false)
    {
        if (reason?.Length > 500) return BadRequest("Motivazione troppo lunga (massimo 500 caratteri).");
        var row = await db.GiftVouchers.FindAsync(id);
        if (row == null) return NotFound();
        if (row.Version != version) { TempData["VoucherMessage"] = "Il buono e' stato aggiornato da un altro operatore. Controlla lo stato."; return RedirectToAction(returnToList ? nameof(Index) : nameof(Dettaglio), new { id }); }
        var error = row.ChangeState(operation, User.IsInRole("Admin"), Actor, reason);
        if (error == null)
        {
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateConcurrencyException) { error = "Operazione gia' effettuata o modifica contemporanea. Controlla lo stato aggiornato."; }
        }
        TempData["VoucherMessage"] = error ?? (operation switch
        {
            "riscatta" => $"Buono {row.Code} riscattato interamente.",
            "ripristina" => $"Riscatto annullato. Stato del buono: {row.Status}.",
            "pagato" => "Pagamento confermato.",
            "annulla" => "Buono annullato e conservato nello storico.",
            _ => "Operazione registrata."
        });
        return RedirectToAction(returnToList ? nameof(Index) : nameof(Dettaglio), new { id });
    }

    [HttpPost, Authorize(Roles = "Admin"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Elimina(Guid id, int version)
    {
        var row = await db.GiftVouchers.FindAsync(id);
        if (row == null) return NotFound();
        if (row.Version != version)
        {
            TempData["VoucherMessage"] = "Il buono e' cambiato: controllalo prima di eliminarlo.";
            return RedirectToAction(nameof(Dettaglio), new { id });
        }
        db.GiftVouchers.Remove(row);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException)
        {
            TempData["VoucherMessage"] = "Il buono e' stato modificato da un altro operatore. Eliminazione non eseguita.";
            return RedirectToAction(nameof(Index));
        }
        TempData["VoucherMessage"] = $"Buono {row.Code} eliminato definitivamente.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, Authorize(Roles = "Admin"), ValidateAntiForgeryToken, RequestSizeLimit(2200000)]
    public async Task<IActionResult> Firma(IFormFile? file)
    {
        if (file == null || file.Length == 0 || file.Length > 2000000) return BadRequest("Carica una firma PNG o JPG entro 2 MB.");
        using var input = file.OpenReadStream();
        using var memory = new MemoryStream(); await input.CopyToAsync(memory);
        using var data = SKData.CreateCopy(memory.ToArray());
        using var codec = SKCodec.Create(data);
        if (codec == null || codec.EncodedFormat is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png) || codec.Info.Width * (long)codec.Info.Height > 12000000)
            return BadRequest("Usa un'immagine PNG o JPG valida, massimo 12 megapixel.");
        using var bitmap = SKBitmap.Decode(codec);
        if (bitmap == null) return BadRequest("Immagine non leggibile.");
        using var image = SKImage.FromBitmap(bitmap);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        var value = Convert.ToBase64String(png.ToArray());
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO \"AppSettings\" (\"Key\", \"Value\") VALUES ({SignatureKey}, {value}) ON CONFLICT (\"Key\") DO UPDATE SET \"Value\" = EXCLUDED.\"Value\"");
        TempData["VoucherMessage"] = "Firma salvata nell'area protetta.";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> Esporta(Guid id, string format = "preview")
    {
        if (format is not ("preview" or "pdf" or "jpg")) return BadRequest();
        var row = await db.GiftVouchers.AsNoTracking().SingleOrDefaultAsync(v => v.Id == id);
        if (row == null) return NotFound();
        var signature = await db.AppSettings.Where(s => s.Key == SignatureKey).Select(s => s.Value).SingleOrDefaultAsync();
        if (signature == null) return BadRequest("Firma non configurata.");
        try
        {
            var bytes = renderer.Render(row, Convert.FromBase64String(signature), format);
            return format == "preview" ? File(bytes, "image/jpeg") : File(bytes, format == "pdf" ? "application/pdf" : "image/jpeg", row.Code + "." + format);
        }
        catch (InvalidDataException) { return BadRequest("Testi troppo lunghi per il buono: accorcia la dedica o i dati di contatto."); }
    }
}
