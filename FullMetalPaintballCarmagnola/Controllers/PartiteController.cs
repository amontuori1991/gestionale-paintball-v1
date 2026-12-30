using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
// using DocumentFormat.OpenXml.InkML; // non serve qui, puoi rimuoverlo
using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Full_Metal_Paintball_Carmagnola.Controllers
{
    [Authorize(Policy = "Prenotazioni")]
    public class PartiteController : Controller
    {
        private readonly TesseramentoDbContext _dbContext;
        private readonly IConfiguration _configuration;
        private readonly IEmailService _emailService;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly IWebHostEnvironment _env;
        private readonly PricingCatalogService _pricingCatalogService;
        private readonly StaffRegistryService _staffRegistryService;
        private readonly WeatherForecastService _weatherForecastService;
        private readonly PhotoAlbumService _photoAlbumService;

        private static readonly Regex NonDigitRegex = new(@"[^\d]", RegexOptions.Compiled);
        private static readonly string[] KnownPhonePrefixes =
        {
            "420", "421", "423", "386", "385", "387", "381", "380", "351", "352", "353", "354", "355", "356", "357", "358", "359",
            "212", "213", "216", "218", "220", "221", "222", "223", "224", "225", "226", "227", "228", "229",
            "230", "231", "232", "233", "234", "235", "236", "237", "238", "239",
            "240", "241", "242", "243", "244", "245", "246", "247", "248", "249",
            "250", "251", "252", "253", "254", "255", "256", "257", "258", "260", "261", "262", "263", "264", "265", "266", "267", "268", "269",
            "297", "298", "299", "376", "377", "378", "379", "590", "591", "592", "593", "594", "595", "596", "597", "598", "599",
            "39", "33", "34", "41", "44", "49", "31", "32", "43", "45", "46", "47", "48", "36", "40", "30", "37", "38",
            "1", "7"
        };

        private readonly TelegramOutboxWakeup? _telegramWakeup;

        public PartiteController(
            TesseramentoDbContext dbContext,
            IConfiguration configuration,
            IEmailService emailService,
            UserManager<ApplicationUser> userManager,
            IWebHostEnvironment env,
            PricingCatalogService pricingCatalogService,
            StaffRegistryService staffRegistryService,
            WeatherForecastService weatherForecastService,
            PhotoAlbumService photoAlbumService, TelegramOutboxWakeup? telegramWakeup = null)
        {
            _dbContext = dbContext;
            _configuration = configuration;
            _emailService = emailService;
            _userManager = userManager;
            _env = env;
            _pricingCatalogService = pricingCatalogService;
            _telegramWakeup = telegramWakeup;
            _staffRegistryService = staffRegistryService;
            _weatherForecastService = weatherForecastService;
            _photoAlbumService = photoAlbumService;
        }

        private async Task SendNotificationToAllUsers(string subject, string messageHtml)
        {
            var users = await _userManager.Users.Where(u => u.IsApproved).ToListAsync();
            var adminEmails = _configuration.GetSection("AdminNotifications").Get<string[]>();

            foreach (var user in users)
            {
                if (!string.IsNullOrEmpty(user.Email))
                {
                    try { await _emailService.SendEmailAsync(user.Email, subject, messageHtml); }
                    catch (Exception ex) { Console.WriteLine($"Errore nell'invio email a {user.Email}: {ex.Message}"); }
                }
            }

            if (adminEmails != null && adminEmails.Any())
            {
                foreach (var adminEmail in adminEmails)
                {
                    if (!string.IsNullOrEmpty(adminEmail))
                    {
                        try { await _emailService.SendEmailAsync(adminEmail, subject, messageHtml); }
                        catch (Exception ex) { Console.WriteLine($"Errore nell'invio email all'admin {adminEmail}: {ex.Message}"); }
                    }
                }
            }
        }

        private static void NormalizzaContattoRiferimento(Partita partita)
        {
            partita.NomeRiferimento = string.IsNullOrWhiteSpace(partita.NomeRiferimento)
                ? null
                : partita.NomeRiferimento.Trim();

            var prefisso = (partita.PrefissoTelefonoRiferimento ?? string.Empty).Trim();
            var numeroOriginale = (partita.TelefonoRiferimento ?? string.Empty).Trim();
            var numeroCompatto = numeroOriginale.Replace(" ", string.Empty).Replace("-", string.Empty).Replace(".", string.Empty).Replace("/", string.Empty);

            if (numeroCompatto.StartsWith("00", StringComparison.Ordinal))
            {
                var digits = numeroCompatto[2..];
                if (TrySplitInternationalPhone(digits, out var parsedPrefix, out var parsedNumber))
                {
                    prefisso = "+" + parsedPrefix;
                    numeroCompatto = parsedNumber;
                }
            }
            else if (numeroCompatto.StartsWith("+", StringComparison.Ordinal))
            {
                var digits = NonDigitRegex.Replace(numeroCompatto, string.Empty);
                if (TrySplitInternationalPhone(digits, out var parsedPrefix, out var parsedNumber))
                {
                    prefisso = "+" + parsedPrefix;
                    numeroCompatto = parsedNumber;
                }
            }
            else if (string.IsNullOrWhiteSpace(prefisso))
            {
                var digits = NonDigitRegex.Replace(numeroCompatto, string.Empty);
                if (TrySplitInternationalPhone(digits, out var parsedPrefix, out var parsedNumber))
                {
                    prefisso = "+" + parsedPrefix;
                    numeroCompatto = parsedNumber;
                }
            }

            var prefissoDigits = NonDigitRegex.Replace(prefisso, string.Empty);
            partita.PrefissoTelefonoRiferimento = string.IsNullOrWhiteSpace(prefissoDigits)
                ? null
                : "+" + prefissoDigits;

            partita.TelefonoRiferimento = string.IsNullOrWhiteSpace(numeroCompatto)
                ? null
                : NonDigitRegex.Replace(numeroCompatto, string.Empty);
        }

        internal static bool IsKnownPrefix(string code) => KnownPhonePrefixes.Contains(code);

        private static bool TrySplitInternationalPhone(string digits, out string prefix, out string number)
        {
            prefix = string.Empty;
            number = string.Empty;
            if (string.IsNullOrWhiteSpace(digits) || digits.Length < 7)
                return false;

            foreach (var knownPrefix in KnownPhonePrefixes.OrderByDescending(p => p.Length))
            {
                if (digits.StartsWith(knownPrefix, StringComparison.Ordinal) && digits.Length > knownPrefix.Length + 5)
                {
                    prefix = knownPrefix;
                    number = digits[knownPrefix.Length..];
                    return true;
                }
            }

            prefix = digits[..Math.Min(3, digits.Length - 6)];
            number = digits[prefix.Length..];
            return !string.IsNullOrWhiteSpace(prefix) && number.Length >= 6;
        }

        private static string GetNomeReferente(Partita partita)
        {
            return !string.IsNullOrWhiteSpace(partita.NomeRiferimento)
                ? partita.NomeRiferimento.Trim()
                : partita.Riferimento?.Trim() ?? string.Empty;
        }

        private static string NormalizeNazionalita(string? nazionalita)
        {
            return string.Equals(nazionalita?.Trim(), "ENG", StringComparison.OrdinalIgnoreCase) ? "ENG" : "ITA";
        }

        // ----------- INDEX -----------
        public async Task<IActionResult> Index()
        {
            await PopulateListinoLabelsAsync();
            var activeStaff = await _staffRegistryService.GetStaffAsync();
            ViewBag.StaffList = activeStaff;

            var partite = await _dbContext.Partite
                .Include(p => p.Tesseramenti)
                .ToListAsync();

            var oggi = DateTime.UtcNow.Date; // solo data
            var dueSettimaneFa = oggi.AddDays(-14);

            if (User.IsInRole("Admin") || User.IsInRole("Staff"))
                ViewBag.EventiTorneo = await _dbContext.Tornei.AsNoTracking()
                    .Where(t => t.Data >= dueSettimaneFa).OrderBy(t => t.Data).ThenBy(t => t.OraInizio)
                    .ToListAsync();

            // Date presenti tra le partite
            var datePartite = partite.Select(p => p.Data.Date).Distinct().ToList();
            if (datePartite.Count == 0) datePartite.Add(oggi);

            var minData = datePartite.Min();
            var maxData = datePartite.Max();

            // Reperibilità in quel range
            var assenzeCalendario = await _dbContext.AssenzeCalendario
                .Where(a => a.Data >= minData && a.Data <= maxData)
                .ToListAsync();

            foreach (var partita in partite)
            {
                var giorno = partita.Data.Date;
                var assenza = assenzeCalendario.FirstOrDefault(a => a.Data == giorno);
                partita.Reperibile = assenza?.Reperibile ?? "In attesa";
            }

            var partiteFuture = partite
                .Where(p => p.Data.Date >= oggi && !p.IsDeleted)
                .OrderBy(p => p.Data + p.OraInizio)
                .ToList();

            var partitePassate = partite
                .Where(p => p.Data.Date < oggi && p.Data.Date >= dueSettimaneFa && !p.IsDeleted)
                .OrderByDescending(p => p.Data + p.OraInizio)
                .ToList();

            var partiteCancellate = partite
                .Where(p => p.IsDeleted && p.Data.Date >= dueSettimaneFa)
                .OrderByDescending(p => p.Data + p.OraInizio)
                .ToList();

            ViewBag.WeatherByPartitaId = await _weatherForecastService.GetWeatherForPartiteAsync(partiteFuture);
            ViewBag.PartiteCancellate = partiteCancellate;
            ViewBag.PartiteFuture = partiteFuture;
            ViewBag.PartitePassate = partitePassate;

            // ✅ STAFF DISPONIBILE/IN ATTESA PER DATA (Presente == true || Presente == null)
            var tutteLePartiteMostrate = partiteFuture
                .Concat(partitePassate)
                .Concat(partiteCancellate)
                .ToList();

            var dateMostrate = tutteLePartiteMostrate
                .Select(p => p.Data.Date)
                .Distinct()
                .ToList();

            var presenzeStaff = await _dbContext.PresenzaStaff
                .Where(p => dateMostrate.Contains(p.Data))
                .ToListAsync();

            var staffStatiPerData = presenzeStaff
                .Where(p => activeStaff.Contains(p.NomeStaff))
                .GroupBy(p => p.Data.Date)
                .ToDictionary(
                    g => g.Key,
                    g => g.GroupBy(p => p.NomeStaff, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(n => n.Key, n => n.OrderByDescending(p => p.Id).First().Presente,
                            StringComparer.OrdinalIgnoreCase)
                );

            ViewBag.StaffStatiPerData = staffStatiPerData;
            ViewBag.StaffDisponibiliPerData = staffStatiPerData.ToDictionary(
                g => g.Key, g => g.Value.Where(p => p.Value != false).Select(p => p.Key).OrderBy(n => n).ToList());

            return View();
        }

        // ----------- CREATE -----------
        public async Task<IActionResult> Create()
        {
            var catalog = await _pricingCatalogService.GetCatalogAsync();
            await PopulateListinoOptionsAsync(catalog.CurrentListinoId);
            return View(new Partita
            {
                Data = DateTime.Today,
                Listino = catalog.CurrentListinoId,
                Nazionalita = "ITA"
            });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create(Partita partita)
        {
            if (!User.IsInRole("Admin") && new[] { partita.Staff1, partita.Staff2, partita.Staff3, partita.Staff4 }
                .Any(name => !string.IsNullOrWhiteSpace(name)))
                return Forbid();

            NormalizeDurationModelState(partita);

            if (partita.NumeroPartecipanti <= 0)
            {
                ModelState.AddModelError(nameof(Partita.NumeroPartecipanti), "Inserisci il numero di partecipanti.");
            }

            if (!MatchesDuration(partita.Durata, 1.0) && !MatchesDuration(partita.Durata, 1.5) && !MatchesDuration(partita.Durata, 2.0))
            {
                ModelState.AddModelError(nameof(Partita.Durata), "Seleziona una durata valida.");
            }

            if (!ModelState.IsValid)
            {
                await PopulateListinoOptionsAsync(partita.Listino);
                return View(partita);
            }

            partita.Listino = await ResolveValidListinoIdAsync(partita.Listino);
            partita.Nazionalita = NormalizeNazionalita(partita.Nazionalita);
            NormalizzaContattoRiferimento(partita);

            // 👇 forza UTC anche se prendi solo la data
            partita.Data = DateTime.SpecifyKind(partita.Data.Date, DateTimeKind.Utc);
            if (!partita.Caccia)
                partita.CacciaDoppia = false;

            await using var bookingTransaction = await _dbContext.Database.BeginTransactionAsync();
            await BookingSlotGuard.LockAsync(_dbContext);
            var slotError = await BookingSlotGuard.CheckAsync(_dbContext, partita.Data, partita.OraInizio, partita.Durata);
            if (slotError != null)
            {
                await bookingTransaction.RollbackAsync();
                await bookingTransaction.DisposeAsync();
                ModelState.AddModelError(nameof(Partita.OraInizio), slotError);
                await PopulateListinoOptionsAsync(partita.Listino);
                return View(partita);
            }
            // INSERIMENTO AUTOMATICO PER PARTITE INFRASETTIMANALI
            var data = partita.Data; // è già UTC alla mezzanotte
            if (data.DayOfWeek != DayOfWeek.Saturday && data.DayOfWeek != DayOfWeek.Sunday)
            {
                var giorno = CultureInfo.CurrentCulture.TextInfo
                    .ToTitleCase(data.ToString("dddd", CultureInfo.GetCultureInfo("it-IT")));

                if (!await _dbContext.AssenzeCalendario.AnyAsync(r => r.Data == data))
                {
                    _dbContext.AssenzeCalendario.Add(new AssenzaCalendario
                    {
                        Data = data,
                        Giorno = giorno,
                        Reperibile = "In attesa"
                    });
                }

                var staffList = await _staffRegistryService.GetStaffAsync();
                foreach (var nome in staffList)
                {
                    if (!await _dbContext.PresenzaStaff.AnyAsync(p => p.Data == data && p.NomeStaff == nome))
                    {
                        _dbContext.PresenzaStaff.Add(new PresenzaStaff
                        {
                            Data = data,
                            Giorno = giorno,
                            NomeStaff = nome,
                            Presente = null
                        });
                    }
                }
            }

            _dbContext.Add(partita);
            await _dbContext.SaveChangesAsync();
            await bookingTransaction.CommitAsync();
            _telegramWakeup?.NotifyMaintenance();
            await bookingTransaction.DisposeAsync();

            string oraFormattata = $"{(int)partita.OraInizio.TotalHours:D2}:{partita.OraInizio.Minutes:D2}";
            var subject = $"NUOVA PARTITA: {partita.Data:dd/MM/yyyy} - {oraFormattata}";
            string tipologia = (partita.Tipo?.Equals("kids", StringComparison.OrdinalIgnoreCase) ?? false) ? "KIDS" : "Adulti";

            string extra = "";
            if (partita.ColpiIllimitati) extra += "♾️ Colpi Illimitati<br>";
            if (partita.Caccia)
            {
                var catalog = await _pricingCatalogService.GetCatalogAsync();
                var rabbitPrice = GetRabbitPrice(catalog, partita.CacciaDoppia, partita.Listino);
                var labelX2 = partita.CacciaDoppia
                    ? $" x2 ({PricingCatalogService.FormatCurrency(rabbitPrice)})"
                    : $" ({PricingCatalogService.FormatCurrency(rabbitPrice)})";
                extra += $"🐰 Caccia al Coniglio{labelX2}<br>";
            }

            if (string.IsNullOrWhiteSpace(extra)) extra = "—";

            var messageHtml = $@"
<html><body><div style='font-family:Arial,sans-serif;line-height:1.5;'>
<p>Ciao,</p><p>È stata inserita una nuova partita!</p>
<p><strong>Data:</strong> {partita.Data:dd/MM/yyyy}<br>
<strong>Orario:</strong> {oraFormattata}<br>
<strong>Durata:</strong> {partita.Durata:0.##} ore<br>
<strong>Numero partecipanti:</strong> {partita.NumeroPartecipanti}<br>
<strong>Tipologia:</strong> {tipologia}<br>
<strong>Extra:</strong><br>{extra}</p>
<p>Controlla il calendario per maggiori dettagli.</p>
<p>Il team di Full Metal Paintball Carmagnola</p>
</div></body></html>";

            if (!_env.IsDevelopment())
                await SendNotificationToAllUsers(subject, messageHtml);

            return RedirectToAction(nameof(Index));
        }


        // ----------- EDIT -----------
        public async Task<IActionResult> Edit(int? id)
        {
            if (id == null) return NotFound();
            var partita = await _dbContext.Partite.FindAsync(id);
            if (partita == null) return NotFound();

            await PopulateListinoOptionsAsync(partita.Listino);
            return View(partita);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Edit(int id, Partita partita)
        {
            if (id != partita.Id) return NotFound();
            NormalizeDurationModelState(partita);
            if (!MatchesDuration(partita.Durata, 1.0) && !MatchesDuration(partita.Durata, 1.5) && !MatchesDuration(partita.Durata, 2.0))
            {
                ModelState.AddModelError(nameof(Partita.Durata), "Seleziona una durata valida.");
            }

            if (!ModelState.IsValid)
            {
                await PopulateListinoOptionsAsync(partita.Listino);
                return View(partita);
            }
            if (!partita.Caccia)
                partita.CacciaDoppia = false;
            partita.Listino = await ResolveValidListinoIdAsync(partita.Listino);
            await using var bookingTransaction = await _dbContext.Database.BeginTransactionAsync();
            await BookingSlotGuard.LockAsync(_dbContext);
            var existingPartita = await _dbContext.Partite.FindAsync(id);
            if (existingPartita == null) return NotFound();
            var changesSlot = existingPartita.Data.Date != partita.Data.Date ||
                existingPartita.OraInizio != partita.OraInizio || existingPartita.Durata != partita.Durata;
            if (changesSlot && !existingPartita.IsDeleted)
            {
                var slotError = await BookingSlotGuard.CheckAsync(_dbContext, partita.Data, partita.OraInizio, partita.Durata, id);
                if (slotError != null)
                {
                    await bookingTransaction.RollbackAsync();
                await bookingTransaction.DisposeAsync();
                    ModelState.AddModelError(nameof(Partita.OraInizio), slotError);
                    await PopulateListinoOptionsAsync(partita.Listino);
                    return View(partita);
                }
            }

            // 👇 forza UTC anche qui
            existingPartita.Data = DateTime.SpecifyKind(partita.Data.Date, DateTimeKind.Utc);

            existingPartita.OraInizio = partita.OraInizio;
            existingPartita.Durata = partita.Durata;
            existingPartita.NumeroPartecipanti = partita.NumeroPartecipanti;
            existingPartita.Caparra = partita.Caparra;
            existingPartita.CaparraConfermata = partita.CaparraConfermata;
            existingPartita.MetodoPagamentoCaparra = partita.MetodoPagamentoCaparra;
            existingPartita.Torneo = partita.Torneo;
            existingPartita.ColpiIllimitati = partita.ColpiIllimitati;
            existingPartita.Caccia = partita.Caccia;
            existingPartita.CacciaDoppia = partita.CacciaDoppia;
            existingPartita.Nazionalita = NormalizeNazionalita(partita.Nazionalita);
            existingPartita.Riferimento = partita.Riferimento;
            NormalizzaContattoRiferimento(partita);
            existingPartita.NomeRiferimento = partita.NomeRiferimento;
            existingPartita.PrefissoTelefonoRiferimento = partita.PrefissoTelefonoRiferimento;
            existingPartita.TelefonoRiferimento = partita.TelefonoRiferimento;
            existingPartita.Annotazioni = partita.Annotazioni;
            existingPartita.Tipo = partita.Tipo;
            existingPartita.Listino = partita.Listino;

            try
            {
                await _dbContext.SaveChangesAsync();
                await bookingTransaction.CommitAsync();
                _telegramWakeup?.NotifyMaintenance();
            }
            catch (DbUpdateConcurrencyException)
            {
                if (!await _dbContext.Partite.AnyAsync(p => p.Id == id)) return NotFound();
                throw;
            }

            return RedirectToAction(nameof(Index));
        }


        // ----------- LISTE / VISTE SUPPORTO -----------
        [HttpGet]
        public async Task<IActionResult> Semplificata()
        {
            await PopulateListinoLabelsAsync();

            var oggi = DateTime.UtcNow.Date;

            var partite = await _dbContext.Partite
                .Where(p => p.Data.Date >= oggi && !p.IsDeleted)
                .OrderBy(p => p.Data)
                .ThenBy(p => p.OraInizio)
                .ToListAsync();

            var assenze = await _dbContext.AssenzeCalendario
                .Where(a => a.Data >= oggi)
                .ToListAsync();

            foreach (var partita in partite)
            {
                var assenza = assenze.FirstOrDefault(a => a.Data == partita.Data.Date);
                partita.Reperibile = assenza?.Reperibile ?? "In attesa";
            }

            return View(partite);
        }

        [HttpGet]
        public async Task<IActionResult> Archivio()
        {
            var oggi = DateTime.UtcNow.Date;
            var sogliaArchivio = oggi.AddDays(-14);

            var partite = await _dbContext.Partite
                .Where(p => p.Data < sogliaArchivio)
                .OrderByDescending(p => p.Data)
                .ToListAsync();

            var archivio = new Dictionary<int, Dictionary<int, List<Partita>>>();

            foreach (var partita in partite)
            {
                var anno = partita.Data.Year;
                var mese = partita.Data.Month;

                if (!archivio.ContainsKey(anno))
                    archivio[anno] = new Dictionary<int, List<Partita>>();

                if (!archivio[anno].ContainsKey(mese))
                    archivio[anno][mese] = new List<Partita>();

                archivio[anno][mese].Add(partita);
            }

            var model = new ArchivioViewModel { Archivio = archivio };
            return View(model);
        }

        [HttpGet]
        public async Task<IActionResult> GeneraMessaggioDettagli(int id)
        {
            var partita = _dbContext.Partite.FirstOrDefault(p => p.Id == id);
            if (partita == null)
                return Json(new { success = false, messaggio = "Partita non trovata." });

            string messaggio = $@"
<strong>Data:</strong> {partita.Data:dd/MM/yyyy}<br>
<strong>Ora:</strong> {partita.OraInizio}<br>
<strong>Riferimento:</strong> {GetNomeReferente(partita)}<br>
<strong>Durata:</strong> {partita.Durata} ore<br>
<strong>Partecipanti:</strong> {partita.NumeroPartecipanti}<br>
<strong>Caparra:</strong> {partita.Caparra:0.00}€<br>";

            if (partita.Torneo) messaggio += "<strong>🏆 Torneo</strong><br>";
            if (partita.ColpiIllimitati) messaggio += "<strong>♾️ Colpi Illimitati</strong><br>";
            if (partita.Caccia)
            {
                var catalog = await _pricingCatalogService.GetCatalogAsync();
                var labelX2 = partita.CacciaDoppia ? " x2" : "";
                var prezzo = PricingCatalogService.FormatCurrency(GetRabbitPrice(catalog, partita.CacciaDoppia, partita.Listino));
                messaggio += $"<strong>🐰 Caccia al Coniglio{labelX2} ({prezzo})</strong><br>";
            }

            return Json(new { success = true, messaggio });
        }

        // ----------- DELETE (GET + POST) -----------
        public async Task<IActionResult> Delete(int? id)
        {
            if (id == null) return NotFound();
            var partita = await _dbContext.Partite.FirstOrDefaultAsync(p => p.Id == id);
            return partita == null ? NotFound() : View(partita);
        }

        [HttpPost, ActionName("Delete")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteConfirmed(int id)
        {
            var partita = await _dbContext.Partite.FindAsync(id);
            if (partita != null)
            {
                // soft-delete
                partita.IsDeleted = true;
                await _dbContext.SaveChangesAsync();
                _telegramWakeup?.NotifyMaintenance();

                string oraFormattata = $"{(int)partita.OraInizio.TotalHours:D2}:{partita.OraInizio.Minutes:D2}";
                var subject = $"PARTITA CANCELLATA: {partita.Data:dd/MM/yyyy} - {oraFormattata}";
                var messageHtml = $@"<html><body><p>Ciao,</p><p>Una partita è stata cancellata.</p>
<p><strong>Data:</strong> {partita.Data:dd/MM/yyyy}</p>
<p><strong>Orario:</strong> {oraFormattata}</p>
<p><strong>Annotazioni:</strong> {partita.Annotazioni}</p>
<p>Controlla il calendario per gli aggiornamenti.</p>
<p>Il team di Full Metal Paintball Carmagnola</p></body></html>";

                if (!string.Equals(_env.EnvironmentName, "Development", StringComparison.OrdinalIgnoreCase))
                    await SendNotificationToAllUsers(subject, messageHtml);

                // ATTENZIONE: doppia variabile per evitare il crash su timestamptz
                var giorno = partita.Data.Date;                                  // per colonne DATE (Unspecified)
                var giornoUtc = DateTime.SpecifyKind(partita.Data.Date, DateTimeKind.Utc); // per Partite (timestamptz)

                // Se nello stesso giorno (stessa data) ci sono ALTRE partite confermate (caparra) non cancellate,
                // NON rimuovere le righe infrasettimanali
                bool altreConfermate = await _dbContext.Partite
                    .AnyAsync(p => p.Id != id
                                && p.CaparraConfermata
                                && !p.IsDeleted
                                && p.Data.Date == giornoUtc); // confronto su Partite (timestamptz) → parametro UTC

                if (!altreConfermate
                    && giorno.DayOfWeek != DayOfWeek.Saturday
                    && giorno.DayOfWeek != DayOfWeek.Sunday)
                {
                    // Queste tabelle hanno colonne DATE → usa 'giorno' (Unspecified va bene)
                    var assenza = await _dbContext.AssenzeCalendario.FirstOrDefaultAsync(a => a.Data == giorno);
                    if (assenza != null) _dbContext.AssenzeCalendario.Remove(assenza);

                    var presenze = _dbContext.PresenzaStaff.Where(p => p.Data == giorno);
                    _dbContext.PresenzaStaff.RemoveRange(presenze);

                    await _dbContext.SaveChangesAsync();
                }
            }

            return RedirectToAction(nameof(Index));
        }


        // ----------- TESSERATI / POPUP -----------
        public async Task<IActionResult> TesseratiPerPartita(int id)
        {
            var partita = await _dbContext.Partite
                                          .Include(p => p.Tesseramenti)
                                          .FirstOrDefaultAsync(p => p.Id == id);

            if (partita == null) return NotFound();

            string oraPartitaFormattata = partita.OraInizio.ToString(@"hh\:mm");

            var viewModel = new TesseratiPerPartitaViewModel
            {
                PartitaId = partita.Id,
                DataPartita = partita.Data,
                OraPartita = oraPartitaFormattata,
                Tesserati = partita.Tesseramenti
                                   .OrderBy(t => t.Nome)
                                   .ThenBy(t => t.Cognome)
                                   .Select(t => new TesseramentoViewModel
                                   {
                                       Id = t.Id,
                                       Nome = t.Nome,
                                       Cognome = t.Cognome,
                                       DataCreazione = t.DataCreazione,
                                       PartitaId = t.PartitaId,
                                       NoTesseramento = t.NoTesseramento
                                   }).ToList()
            };

            return View(viewModel);
        }

        [HttpGet]
        public async Task<IActionResult> TesseratiPerPopup(int id)
        {
            var partita = await _dbContext.Partite
                .AsNoTracking()
                .Include(p => p.Tesseramenti)
                .FirstOrDefaultAsync(p => p.Id == id);

            if (partita == null)
                return Content("<div class=\"alert alert-warning\">Partita non trovata.</div>", "text/html", Encoding.UTF8);

            var tesserati = (partita.Tesseramenti ?? new List<Tesseramento>())
                .OrderBy(t => t.Nome)
                .ThenBy(t => t.Cognome)
                .ToList();

            if (!tesserati.Any())
                return Content("<div class=\"alert alert-info mb-0\">Nessun tesserato registrato per questa partita.</div>", "text/html", Encoding.UTF8);

            var html = new StringBuilder();
            html.Append("<div class=\"list-group\">");

            foreach (var t in tesserati)
            {
                var nome = HtmlEncoder.Default.Encode($"{t.Nome} {t.Cognome}");
                html.Append("<div class=\"list-group-item d-flex justify-content-between align-items-center gap-2\">");
                html.Append("<span>").Append(nome).Append("</span>");

                if (t.NoTesseramento)
                {
                    html.Append("<span class=\"badge text-bg-warning\">No Tesseramento</span>");
                }
                else
                {
                    html.Append("<span class=\"badge text-bg-success\">Da tesserare</span>");
                }

                html.Append("</div>");
            }

            html.Append("</div>");
            return Content(html.ToString(), "text/html", Encoding.UTF8);
        }

        [AllowAnonymous]
        public async Task<IActionResult> VisualizzaTesseratiPubblico(int id)
        {
            var partita = await _dbContext.Partite
                                          .Include(p => p.Tesseramenti)
                                          .FirstOrDefaultAsync(p => p.Id == id);
            if (partita == null) return NotFound();

            var tesseratiPubblici = partita.Tesseramenti
                                           .Select(t => new TesseramentoPubblicoViewModel
                                           {
                                               Nome = t.Nome,
                                               Cognome = t.Cognome
                                           })
                                           .OrderBy(t => t.Nome)
                                           .ThenBy(t => t.Cognome)
                                           .ToList();

            var model = new PartitaPubblicoViewModel
            {
                PartitaId = partita.Id,
                DataPartita = partita.Data,
                OraPartita = partita.OraInizio,
                NumeroPartecipanti = partita.NumeroPartecipanti,
                Tesserati = tesseratiPubblici
            };

            return View(model);
        }

        // ----------- CAPARRE / AZIONI VARIE -----------
        public async Task<IActionResult> Caparre(string? stato, DateTime? dataDa, DateTime? dataA)
        {
            ViewData["FiltroStato"] = stato;
            ViewData["FiltroDataDa"] = dataDa?.ToString("yyyy-MM-dd");
            ViewData["FiltroDataA"] = dataA?.ToString("yyyy-MM-dd");
            var query = _dbContext.Partite.Where(p => p.Caparra > 0);
            if (stato == "attiva") query = query.Where(p => !p.IsDeleted);
            if (stato == "cancellata") query = query.Where(p => p.IsDeleted);
            if (dataDa.HasValue)
            {
                var from = DateTime.SpecifyKind(dataDa.Value.Date, DateTimeKind.Utc);
                query = query.Where(p => p.Data >= from);
            }
            if (dataA.HasValue)
            {
                var to = DateTime.SpecifyKind(dataA.Value.Date, DateTimeKind.Utc);
                query = query.Where(p => p.Data <= to);
            }
            var partite = await query
                .OrderBy(p => p.Data)
                .ThenBy(p => p.OraInizio)
                .ToListAsync();

            return View(partite);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> AggiornaDettagliCaparra(int id, string? annotazioni, string? rimborso)
        {
            if ((rimborso != null && rimborso != "" && rimborso != "SI" && rimborso != "NO") ||
                (annotazioni?.Length ?? 0) > 4000)
                return BadRequest(new { message = "Note o rimborso non validi." });
            // Cancelled bookings retain editable deposit history.
            var partita = await _dbContext.Partite.SingleOrDefaultAsync(p => p.Id == id && p.Caparra > 0);
            if (partita == null) return NotFound(new { message = "Caparra non trovata." });
            partita.Annotazioni = annotazioni;
            partita.Rimborso = string.IsNullOrEmpty(rimborso) ? null : rimborso;
            await _dbContext.SaveChangesAsync();
            return Json(new { success = true });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> CancellaCaparra(int id)
        {
            var partita = await _dbContext.Partite.FindAsync(id);
            if (partita == null) return Json(new { success = false, message = "Partita non trovata." });

            try
            {
                partita.Caparra = 0;
                partita.CaparraConfermata = false;
                partita.MetodoPagamentoCaparra = null;
                // Entity is tracked: update only changed deposit properties, never stale slot fields.
                await _dbContext.SaveChangesAsync();
                return Json(new { success = true, message = "Caparra cancellata con successo." });
            }
            catch
            {
                return Json(new { success = false, message = "Errore durante la cancellazione della caparra." });
            }
        }

        [HttpPost]
        public async Task<JsonResult> InviaRecensione(int id)
        {
            var partita = await _dbContext.Partite.Include(p => p.Tesseramenti).FirstOrDefaultAsync(p => p.Id == id);
            if (partita == null) return Json(new { success = false, message = "Partita non trovata." });

            var emailList = partita.Tesseramenti
                .Where(t => !string.IsNullOrWhiteSpace(t.Email))
                .Select(t => t.Email.Replace(" ", "").ToLowerInvariant())
                .Distinct()
                .ToList();

            if (!emailList.Any()) return Json(new { success = false, message = "Nessuna email trovata per i tesserati." });

            try
            {
                var isEnglish = NormalizeNazionalita(partita.Nazionalita) == "ENG";
                var subject = isEnglish
                    ? "FMP Carmagnola - Your opinion matters!"
                    : "FMP Carmagnola - La tua opinione è importante!";
                var bodyHtml = isEnglish
                    ? $@"<div style='font-family: Arial, sans-serif; text-align: center; background-color: #f7f7f7; padding: 30px;'>
                            <div style='max-width: 600px; margin: auto; background-color: white; padding: 30px; border-radius: 10px; box-shadow: 0 2px 8px rgba(0,0,0,0.1);'>
                                <img src='https://i.imgur.com/K9Ugseg.gif' alt='FMP Carmagnola Logo' style='max-width: 150px; margin-bottom: 20px;' />
                                <h2 style='color: #28a745;'>Hi,</h2>
                                <p>Thank you for choosing A.S.D. Full Metal Paintball Carmagnola. We hope you had a positive experience with us.</p>
                                <p>We would be happy to receive your review:</p>
                                <a href='https://g.page/r/CSY7ElrZDaxMEBM/review' style='display: inline-block; background-color: #28a745; color: white; padding: 12px 24px; border-radius: 6px; font-weight: bold; text-decoration: none; margin: 20px 0;'>Leave a Review</a>
                                <p>Thank you very much for your time!</p>
                                <p>The A.S.D. Full Metal Paintball Carmagnola Team</p>
                            </div>
                        </div>"
                    : $@"<div style='font-family: Arial, sans-serif; text-align: center; background-color: #f7f7f7; padding: 30px;'>
                            <div style='max-width: 600px; margin: auto; background-color: white; padding: 30px; border-radius: 10px; box-shadow: 0 2px 8px rgba(0,0,0,0.1);'>
                                <img src='https://i.imgur.com/K9Ugseg.gif' alt='FMP Carmagnola Logo' style='max-width: 150px; margin-bottom: 20px;' />
                                <h2 style='color: #28a745;'>Ciao,</h2>
                                <p>Grazie per aver scelto A.S.D. Full Metal Paintball Carmagnola. Speriamo che la tua esperienza con noi sia stata positiva.</p>
                                <p>Ci farebbe piacere ricevere una tua recensione:</p>
                                <a href='https://g.page/r/CSY7ElrZDaxMEBM/review' style='display: inline-block; background-color: #28a745; color: white; padding: 12px 24px; border-radius: 6px; font-weight: bold; text-decoration: none; margin: 20px 0;'>Lascia una Recensione</a>
                                <p>Grazie mille per il tuo tempo!</p>
                                <p>Il Team di A.S.D. Full Metal Paintball Carmagnola</p>
                            </div>
                        </div>";

                foreach (var email in emailList)
                    await _emailService.SendEmailAsync(email, subject, bodyHtml);

                return Json(new { success = true, message = "Email inviate con successo!" });
            }
            catch
            {
                return Json(new { success = false, message = "Errore durante l'invio delle email di recensione." });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RimuoviTesserato(int id, int partitaId)
        {
            var tesserato = await _dbContext.Tesseramenti.FindAsync(id);
            if (tesserato != null)
            {
                _dbContext.Tesseramenti.Remove(tesserato);
                await _dbContext.SaveChangesAsync();
            }
            return RedirectToAction("TesseratiPerPartita", new { id = partitaId });
        }

        [HttpPost]
        [Authorize(Roles = "Admin")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> AggiornaStaff(int id, string campo, string valore)
        {
            // Consenti solo i campi Staff1..Staff4 (evita nomi arbitrari via reflection)
            var campiAmmessi = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "Staff1", "Staff2", "Staff3", "Staff4" };
            if (!campiAmmessi.Contains(campo))
                return Json(new { success = false, message = "Campo non valido." });

            var valoreNormalizzato = string.IsNullOrWhiteSpace(valore) ? null : valore.Trim();
            var partita = await _dbContext.Partite.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);
            if (partita == null)
                return NotFound();

            var reperibile = Full_Metal_Paintball_Carmagnola.Helpers.StaffAssignmentOptions.OnCallName(
                await _dbContext.AssenzeCalendario
                    .Where(a => a.Data == partita.Data.Date)
                    .Select(a => a.Reperibile)
                    .FirstOrDefaultAsync());
            var staffAttivi = await _staffRegistryService.GetStaffAsync();

            if (!string.IsNullOrWhiteSpace(valoreNormalizzato))
            {
                var staffValido = staffAttivi.FirstOrDefault(s =>
                    string.Equals(s, valoreNormalizzato, StringComparison.OrdinalIgnoreCase));
                // The calendar grants this additional choice only for the booking's own day.
                if (staffValido == null && Full_Metal_Paintball_Carmagnola.Helpers.StaffAssignmentOptions.IsOnCall(valoreNormalizzato, reperibile))
                    staffValido = reperibile;

                if (staffValido == null)
                {
                    return Json(new
                    {
                        success = false,
                        message = "Anagrafica staff non più attiva. Aggiorna la pagina e seleziona un nominativo valido."
                    });
                }

                valoreNormalizzato = staffValido;
            }

            // Attacco un "guscio" dell'entità per fare un update parziale senza toccare altre colonne
            var entity = new Partita { Id = id };
            _dbContext.Partite.Attach(entity);

            // Imposto il solo campo richiesto
            var prop = typeof(Partita).GetProperty(campo);
            if (prop == null)
                return Json(new { success = false, message = "Campo non valido." });

            prop.SetValue(entity, valoreNormalizzato);

            // Marco come modificata SOLO la proprietà StaffX indicata
            _dbContext.Entry(entity).Property(campo).IsModified = true;

            try
            {
                await _dbContext.SaveChangesAsync();
                return Json(new { success = true });
            }
            catch (Exception ex)
            {
                return Json(new
                {
                    success = false,
                    message = "Errore durante il salvataggio: " + ex.Message + " - Dettaglio: " + ex.InnerException?.Message
                });
            }
        }


        [HttpGet]
        public async Task<IActionResult> PresenzeStaffPopup(string data)
        {
            if (!DateTime.TryParse(data, out var dataParsed))
                return Content("<p>Data non valida.</p>");

            var giorno = DateTime.SpecifyKind(dataParsed.Date, DateTimeKind.Utc);
            var staffAttivi = await _staffRegistryService.GetStaffAsync();
            var staffAttiviSet = staffAttivi.ToHashSet(StringComparer.OrdinalIgnoreCase);

            var presenze = await _dbContext.PresenzaStaff
                .Where(p => p.Data == giorno)
                .ToListAsync();

            presenze = presenze
                .Where(p => staffAttiviSet.Contains(p.NomeStaff))
                .OrderBy(p => p.NomeStaff)
                .ToList();

            if (!presenze.Any())
                return Content("<p>Nessuna disponibilità dello staff registrata per questa data.</p>");

            string html = "<ul style='text-align:left; padding-left:20px;'>";
            foreach (var p in presenze)
            {
                string stato = p.Presente switch { true => "✅ Disponibile", false => "❌ Non disponibile", _ => "⏳ In attesa" };
                html += $"<li><strong>{System.Net.WebUtility.HtmlEncode(p.NomeStaff)}:</strong> {stato}</li>";
            }
            html += "</ul>";

            return Content(html);
        }

        [HttpGet]
        public async Task<IActionResult> GeneraMessaggioPrenotazione(int id, string? lingua = null, bool anteprima = false)
        {
            var partita = _dbContext.Partite.AsNoTracking().FirstOrDefault(p => p.Id == id && (!anteprima || !p.IsDeleted));
            if (partita == null)
                return Json(new { success = false, messaggio = "Partita non trovata." });

            string tipo = partita.Tipo?.ToLowerInvariant() ?? "adulti";
            var catalog = anteprima ? await _pricingCatalogService.GetReadOnlyCatalogAsync() : await _pricingCatalogService.GetCatalogAsync();
            var listinoId = catalog.Listini.Any(l => l.Id == partita.Listino) ? partita.Listino : catalog.CurrentListinoId;

            string prezzo, colpi, extraCaccia, extraCacciaWhatsapp, infoTesseramento, infoTesseramentoWhatsapp;
            decimal? prezzoUnitario = null;
            const decimal quotaTesseramento = 5m;

            if (tipo == "kids")
            {
                var kidsEntry = ResolveKidsPricingEntry(catalog, partita);
                prezzoUnitario = kidsEntry?.GetPrice(listinoId);
                prezzo = prezzoUnitario.HasValue ? PricingCatalogService.FormatCurrency(prezzoUnitario.Value) : "-";
                colpi = string.IsNullOrWhiteSpace(kidsEntry?.IncludedShots) ? "Illimitati" : kidsEntry.IncludedShots;
                extraCaccia = "";
                extraCacciaWhatsapp = "";
                infoTesseramento = "<strong>⚠️ Il prezzo include il tesseramento con validità fino al 31/12.</strong><br>";
                infoTesseramentoWhatsapp = "Il prezzo include il tesseramento con validità fino al 31/12.";
            }
            else
            {
                if (partita.Torneo)
                {
                    var tournamentEntry = catalog.GetEntry(partita.ColpiIllimitati
                        ? PricingEntryCodes.AdultTournamentUnlimited
                        : PricingEntryCodes.AdultTournamentStandard);

                    prezzoUnitario = tournamentEntry?.GetPrice(listinoId);
                    prezzo = prezzoUnitario.HasValue ? PricingCatalogService.FormatCurrency(prezzoUnitario.Value) : "-";
                    colpi = tournamentEntry?.IncludedShots ?? "-";
                }
                else
                {
                    if (partita.ColpiIllimitati)
                    {
                        var unlimitedEntry = ResolveAdultUnlimitedPricingEntry(catalog, partita.Durata);
                        prezzoUnitario = unlimitedEntry?.GetPrice(listinoId);
                        prezzo = prezzoUnitario.HasValue ? PricingCatalogService.FormatCurrency(prezzoUnitario.Value) : "-";
                        colpi = unlimitedEntry?.IncludedShots ?? "-";
                    }
                    else
                    {
                        var standardEntry = ResolveAdultStandardPricingEntry(catalog, partita.Durata);
                        prezzoUnitario = standardEntry?.GetPrice(listinoId);
                        prezzo = prezzoUnitario.HasValue ? PricingCatalogService.FormatCurrency(prezzoUnitario.Value) : "-";
                        colpi = standardEntry?.IncludedShots ?? "-";
                    }
                }

                if (partita.Caccia)
                {
                    var prezzoCaccia = PricingCatalogService.FormatCurrency(GetRabbitPrice(catalog, partita.CacciaDoppia, listinoId));
                    var labelX2 = partita.CacciaDoppia ? " x2" : "";
                    extraCaccia = $"💥 Extra: Caccia al Coniglio{labelX2} {prezzoCaccia}<br>";
                    extraCacciaWhatsapp = $"Extra: Caccia al Coniglio{labelX2} {prezzoCaccia}";
                }
                else
                {
                    extraCaccia = "";
                    extraCacciaWhatsapp = "";
                }

                infoTesseramento = "Da far compilare a tutti i partecipanti entro 3 ore dall'arrivo al campo.<br>";
                infoTesseramentoWhatsapp = "Da far compilare a tutti i partecipanti entro 3 ore dall'arrivo al campo.";
            }

            // Blocco coerenza adulti 2h illimitati
            if (tipo != "kids"
                && partita.ColpiIllimitati
                && Math.Abs(partita.Durata - 2.0) < 0.001)
            {
                return Json(new
                {
                    success = false,
                    messaggio = "Per adulti, la formula '2 ore con colpi illimitati' non è prevista. Modifica la durata o togli gli illimitati."
                });
            }

            string baseUrl = anteprima ? WaLinks.Origin(Request) : $"{Request.Scheme}://{Request.Host}";
            string linkTesseramento = $"{baseUrl}/Tesseramento?partitaId={partita.Id}";
            string linkTesseratiPubblico = $"{baseUrl}/Partite/VisualizzaTesseratiPubblico/{partita.Id}";
            var album = anteprima
                ? await _dbContext.PhotoAlbums.AsNoTracking().SingleOrDefaultAsync(a => a.PartitaId == id)
                : await _photoAlbumService.GetOrCreate(partita.Id, HttpContext.RequestAborted);
            var linkFoto = album == null ? "" : anteprima ? WaLinks.Album(Request, album.Token) : PhotoAlbumService.PublicUrl(Request, album.Token);
            var linkFotoHtml = HtmlEncoder.Default.Encode(linkFoto);
            var supplementoMinimoPartecipanti = "";
            var supplementoMinimoPartecipantiWhatsapp = "";
            if (prezzoUnitario.HasValue && partita.NumeroPartecipanti > 0 && partita.NumeroPartecipanti < 8)
            {
                var personeMancanti = 8 - partita.NumeroPartecipanti;
                var quotaGiocoSenzaTessera = Math.Max(0, prezzoUnitario.Value - quotaTesseramento);
                var totaleDifferenza = personeMancanti * quotaGiocoSenzaTessera;
                var differenzaATesta = totaleDifferenza / partita.NumeroPartecipanti;
                supplementoMinimoPartecipanti = $"⚠️ Il gruppo minimo richiesto è di 8 persone. Essendo in {partita.NumeroPartecipanti}, occorre coprire anche la quota gioco delle {personeMancanti} persone mancanti, escluso il tesseramento da 5€. Supplemento indicativo: {differenzaATesta:0.00}€ a testa.<br>";
                supplementoMinimoPartecipantiWhatsapp = $"Il gruppo minimo richiesto è di 8 persone. Essendo in {partita.NumeroPartecipanti}, occorre coprire anche la quota gioco delle {personeMancanti} persone mancanti, escluso il tesseramento da 5€. Supplemento indicativo: {differenzaATesta:0.00}€ a testa.";
            }

            if (NormalizeNazionalita(lingua ?? partita.Nazionalita) == "ENG")
            {
                var typeLabelEn = $"{(partita.Torneo ? "Tournament + " : "")}{(partita.Tipo?.Equals("kids", StringComparison.OrdinalIgnoreCase) == true ? "KIDS" : "Adults")}";
                var shotsEn = string.Equals(colpi, "Illimitati", StringComparison.OrdinalIgnoreCase) ? "Unlimited" : colpi;
                var membershipInfoEn = tipo == "kids"
                    ? "The price includes membership valid until 31/12."
                    : "All participants must complete it within 3 hours before arriving at the field.";
                var extraRabbitEn = partita.Caccia
                    ? $"Extra: Rabbit Hunt{(partita.CacciaDoppia ? " x2" : "")} {PricingCatalogService.FormatCurrency(GetRabbitPrice(catalog, partita.CacciaDoppia, listinoId))}"
                    : "";

                var missingPlayersHtml = "";
                var missingPlayersWhatsapp = "";
                if (prezzoUnitario.HasValue && partita.NumeroPartecipanti > 0 && partita.NumeroPartecipanti < 8)
                {
                    var missingPeople = 8 - partita.NumeroPartecipanti;
                    var gameFeeWithoutMembership = Math.Max(0, prezzoUnitario.Value - quotaTesseramento);
                    var totalDifference = missingPeople * gameFeeWithoutMembership;
                    var differencePerPerson = totalDifference / partita.NumeroPartecipanti;
                    missingPlayersHtml = $"⚠️ The minimum required group is 8 people. Since you are {partita.NumeroPartecipanti}, the game fee for the {missingPeople} missing people must also be covered, excluding the 5€ membership. Indicative surcharge: {differencePerPerson:0.00}€ per person.<br>";
                    missingPlayersWhatsapp = $"The minimum required group is 8 people. Since you are {partita.NumeroPartecipanti}, the game fee for the {missingPeople} missing people must also be covered, excluding the 5€ membership. Indicative surcharge: {differencePerPerson:0.00}€ per person.";
                }

                string messaggioEn = $@"
Hi! Here is the summary of your booking:<br><br>
📅 Date: {partita.Data:dd/MM/yyyy}<br>
🕒 Time: {partita.OraInizio.ToString(@"hh\:mm")}<br>
👶 Type: {typeLabelEn}<br>
⏳ Duration: {partita.Durata} hours<br>
👤 Contact person: {GetNomeReferente(partita)}<br>
👥 Participants: {partita.NumeroPartecipanti}<br>
💶 Deposit: {partita.Caparra:0.00}€<br>
💰 {prezzo} per person<br>
{missingPlayersHtml}
🎯 Available paintballs: {shotsEn}<br>
{(string.IsNullOrWhiteSpace(extraRabbitEn) ? "" : $"💥 {extraRabbitEn}<br>")}
📎 Membership link: <a href='{linkTesseramento}' target='_blank'>{linkTesseramento}</a><br><br>
{membershipInfoEn}<br>
You can view the registered participants in real time here:<br>
🔎 <a href='{linkTesseratiPubblico}' target='_blank'>{linkTesseratiPubblico}</a><br><br>";

                if (album != null) messaggioEn += $"Photo album: <a href='{linkFotoHtml}' target='_blank'>{linkFotoHtml}</a><br>Photos will appear after upload and remain available for 7 days from upload. Share this link only with your group.<br><br>";

                if (!string.Equals(shotsEn, "Unlimited", StringComparison.OrdinalIgnoreCase))
                    messaggioEn += "Extra paintballs can be purchased at the field.<br><br>";
                else
                    messaggioEn += "<br>";

                messaggioEn += @"📍 Address: Via Ceis 80, Carmagnola<br>
🧺 We have a dedicated picnic area for celebrations, cake cutting and parties, at no extra cost. We only ask you to leave the area clean and take your waste away at the end of the day.<br><br>";

                messaggioEn += @"Please arrive at least 15 minutes before your booking time.<br>
Playing time starts at " + partita.OraInizio.ToString(@"hh\:mm") + @" even in case of delay.<br>
Please communicate participant changes within 3 hours before the start.<br>
The field is outdoors and a changing room is available, but there are no showers: sportswear is recommended.<br>
Contact lenses are recommended; glasses are not recommended under the mask.<br>
Minors can play only with parental authorization.<br>
In case of bad weather we play unless the field is unusable.<br>
Payments only in cash or Satispay, no card payments.<br><br>
We look forward to seeing you! 🎯";

                var messaggioWhatsappEnLines = new List<string>
                {
                    "Hi! Here is the summary of your booking:",
                    "",
                    $"Date: {partita.Data:dd/MM/yyyy}",
                    $"Time: {partita.OraInizio.ToString(@"hh\:mm")}",
                    $"Type: {typeLabelEn}",
                    anteprima ? $"Duration: {WaRules.Duration(partita.Durata, true)}" : $"Duration: {partita.Durata} hours",
                    $"Contact person: {GetNomeReferente(partita)}",
                    $"Participants: {partita.NumeroPartecipanti}",
                    $"Deposit: {partita.Caparra:0.00}€",
                    $"{prezzo} per person"
                };

                if (!string.IsNullOrWhiteSpace(missingPlayersWhatsapp))
                {
                    messaggioWhatsappEnLines.Add("");
                    messaggioWhatsappEnLines.Add(missingPlayersWhatsapp);
                }

                messaggioWhatsappEnLines.Add("");
                messaggioWhatsappEnLines.Add($"Available paintballs: {shotsEn}");
                if (!string.IsNullOrWhiteSpace(extraRabbitEn))
                    messaggioWhatsappEnLines.Add(extraRabbitEn);

                messaggioWhatsappEnLines.Add("");
                messaggioWhatsappEnLines.Add(anteprima ? $"Membership link:\n{linkTesseramento}" : $"Membership link: {linkTesseramento}");
                messaggioWhatsappEnLines.Add(membershipInfoEn);
                messaggioWhatsappEnLines.Add("");
                messaggioWhatsappEnLines.Add("You can view the registered participants in real time here:");
                messaggioWhatsappEnLines.Add(linkTesseratiPubblico);
                messaggioWhatsappEnLines.Add("");
                if (album != null) messaggioWhatsappEnLines.Add(anteprima ? $"Photo album:\n{linkFoto}" : $"Photo album: {linkFoto}");
                if (album != null) messaggioWhatsappEnLines.Add("Photos will appear after upload and remain available for 7 days from upload. Share this link only with your group.");
                messaggioWhatsappEnLines.Add("");

                if (!string.Equals(shotsEn, "Unlimited", StringComparison.OrdinalIgnoreCase))
                {
                    messaggioWhatsappEnLines.Add("Extra paintballs can be purchased at the field.");
                    messaggioWhatsappEnLines.Add("");
                }

                messaggioWhatsappEnLines.Add("Address: " + WaLinks.Field);
                messaggioWhatsappEnLines.Add("We have a dedicated picnic area for celebrations, cake cutting and parties, at no extra cost. We only ask you to leave the area clean and take your waste away at the end of the day.");
                messaggioWhatsappEnLines.Add("");
                messaggioWhatsappEnLines.Add("Please arrive at least 15 minutes before your booking time.");
                messaggioWhatsappEnLines.Add($"Playing time starts at {partita.OraInizio.ToString(@"hh\:mm")} even in case of delay.");
                messaggioWhatsappEnLines.Add("Please communicate participant changes within 3 hours before the start.");
                messaggioWhatsappEnLines.Add("The field is outdoors and a changing room is available, but there are no showers: sportswear is recommended.");
                messaggioWhatsappEnLines.Add("Contact lenses are recommended; glasses are not recommended under the mask.");
                messaggioWhatsappEnLines.Add("Minors can play only with parental authorization.");
                messaggioWhatsappEnLines.Add("In case of bad weather we play unless the field is unusable.");
                messaggioWhatsappEnLines.Add("Payments only in cash or Satispay, no card payments.");
                messaggioWhatsappEnLines.Add("");
                messaggioWhatsappEnLines.Add("We look forward to seeing you!");
                if (anteprima) messaggioWhatsappEnLines.Add("*Full Metal Paintball Carmagnola*");

                return Json(new { success = true, messaggio = messaggioEn, messaggioWhatsapp = string.Join('\n', messaggioWhatsappEnLines) });
            }

            string messaggio = $@"
Ciao! Di seguito il riepilogo della tua prenotazione:<br><br>
📅 Data: {partita.Data:dd/MM/yyyy}<br>
🕒 Orario: {partita.OraInizio.ToString(@"hh\:mm")}<br>
👶 Tipologia: {(partita.Torneo ? "Torneo + " : "")}{(partita.Tipo?.Equals("kids", StringComparison.OrdinalIgnoreCase) == true ? "KIDS" : "Adulti")}<br>
⏳ Durata: {partita.Durata} ore<br> 
👤 Referente: {GetNomeReferente(partita)}<br>
👥 Nr. Partecipanti: {partita.NumeroPartecipanti}<br>
💶 Caparra: {partita.Caparra:0.00}€<br>
💰 {prezzo} a testa<br>
{supplementoMinimoPartecipanti}
🎯 Colpi a disposizione: {colpi}<br>
{extraCaccia}
📎 Link Tesseramento: <a href='{linkTesseramento}' target='_blank'>{linkTesseramento}</a><br><br>
{infoTesseramento}
Potrete visualizzare in tempo reale gli iscritti qui:<br>
🔎 <a href='{linkTesseratiPubblico}' target='_blank'>{linkTesseratiPubblico}</a><br><br>";

            if (album != null) messaggio += $"Album foto: <a href='{linkFotoHtml}' target='_blank'>{linkFotoHtml}</a><br>Le foto compariranno dopo il caricamento e saranno disponibili per 7 giorni dal caricamento. Condividi il link solo con il tuo gruppo.<br><br>";

            if (colpi != "Illimitati")
                messaggio += "Eventuali colpi extra potranno essere acquistati al campo.<br><br>";
            else
                messaggio += "<br>";

            messaggio += @"📍 Ci trovi a: Via Ceis 80, Carmagnola<br>
🧺 Disponiamo di un'area pic-nic dedicata per festeggiamenti, tagli torta e celebrazioni, senza costi aggiuntivi. Vi chiediamo solo di lasciare l'area pulita portando con voi i rifiuti a fine giornata.<br><br>";

            messaggio += @"È richiesto l'arrivo almeno 15 minuti prima della prenotazione.<br>
Il tempo di gioco inizia alle " + partita.OraInizio.ToString(@"hh\:mm") + @" anche in caso di ritardo.<br>
Comunicare variazioni di partecipanti entro 3 ore dall'inizio.<br>
Il campo è all'aperto ed è disponibile uno spogliatoio, ma non sono presenti docce: abbigliamento sportivo consigliato.<br>
Lenti a contatto consigliate, occhiali sconsigliati sotto la maschera.<br>
Minorenni solo se autorizzati dai genitori.<br>
In caso di maltempo si gioca salvo impraticabilità.<br>
Pagamenti solo contanti o Satispay, no bancomat.<br><br>
Ti aspettiamo! 🎯";

            var messaggioWhatsappLines = new List<string>
            {
                "Ciao! Di seguito il riepilogo della tua prenotazione:",
                "",
                $"Data: {partita.Data:dd/MM/yyyy}",
                $"Orario: {partita.OraInizio.ToString(@"hh\:mm")}",
                $"Tipologia: {(partita.Torneo ? "Torneo + " : "")}{(partita.Tipo?.Equals("kids", StringComparison.OrdinalIgnoreCase) == true ? "KIDS" : "Adulti")}",
                anteprima ? $"Durata: {WaRules.Duration(partita.Durata, false)}" : $"Durata: {partita.Durata} ore",
                $"Referente: {GetNomeReferente(partita)}",
                $"Nr. Partecipanti: {partita.NumeroPartecipanti}",
                $"Caparra: {partita.Caparra:0.00}€",
                $"{prezzo} a testa"
            };

            if (!string.IsNullOrWhiteSpace(supplementoMinimoPartecipantiWhatsapp))
            {
                messaggioWhatsappLines.Add("");
                messaggioWhatsappLines.Add(supplementoMinimoPartecipantiWhatsapp);
            }

            messaggioWhatsappLines.Add("");
            messaggioWhatsappLines.Add($"Colpi a disposizione: {colpi}");

            if (!string.IsNullOrWhiteSpace(extraCacciaWhatsapp))
            {
                messaggioWhatsappLines.Add(extraCacciaWhatsapp);
            }

            messaggioWhatsappLines.Add("");
            messaggioWhatsappLines.Add(anteprima ? $"Link Tesseramento:\n{linkTesseramento}" : $"Link Tesseramento: {linkTesseramento}");
            messaggioWhatsappLines.Add(infoTesseramentoWhatsapp);
            messaggioWhatsappLines.Add("");
            messaggioWhatsappLines.Add("Potrete visualizzare in tempo reale gli iscritti qui:");
            messaggioWhatsappLines.Add(linkTesseratiPubblico);
            messaggioWhatsappLines.Add("");
            if (album != null) messaggioWhatsappLines.Add(anteprima ? $"Album foto:\n{linkFoto}" : $"Album foto: {linkFoto}");
            if (album != null) messaggioWhatsappLines.Add("Le foto compariranno dopo il caricamento e saranno disponibili per 7 giorni dal caricamento. Condividi il link solo con il tuo gruppo.");
            messaggioWhatsappLines.Add("");

            if (colpi != "Illimitati")
            {
                messaggioWhatsappLines.Add("Eventuali colpi extra potranno essere acquistati al campo.");
                messaggioWhatsappLines.Add("");
            }

            messaggioWhatsappLines.Add("Ci trovi a: " + WaLinks.Field);
            messaggioWhatsappLines.Add("Disponiamo di un'area pic-nic dedicata per festeggiamenti, tagli torta e celebrazioni, senza costi aggiuntivi. Vi chiediamo solo di lasciare l'area pulita portando con voi i rifiuti a fine giornata.");
            messaggioWhatsappLines.Add("");
            messaggioWhatsappLines.Add("È richiesto l'arrivo almeno 15 minuti prima della prenotazione.");
            messaggioWhatsappLines.Add($"Il tempo di gioco inizia alle {partita.OraInizio.ToString(@"hh\:mm")} anche in caso di ritardo.");
            messaggioWhatsappLines.Add("Comunicare variazioni di partecipanti entro 3 ore dall'inizio.");
            messaggioWhatsappLines.Add("Il campo è all'aperto ed è disponibile uno spogliatoio, ma non sono presenti docce: abbigliamento sportivo consigliato.");
            messaggioWhatsappLines.Add("Lenti a contatto consigliate, occhiali sconsigliati sotto la maschera.");
            messaggioWhatsappLines.Add("Minorenni solo se autorizzati dai genitori.");
            messaggioWhatsappLines.Add("In caso di maltempo si gioca salvo impraticabilità.");
            messaggioWhatsappLines.Add("Pagamenti solo contanti o Satispay, no bancomat.");
            messaggioWhatsappLines.Add("");
            messaggioWhatsappLines.Add("Ti aspettiamo!");
            if (anteprima) messaggioWhatsappLines.Add("*Full Metal Paintball Carmagnola*");

            var messaggioWhatsapp = string.Join('\n', messaggioWhatsappLines);

            return Json(new { success = true, messaggio, messaggioWhatsapp });
        }

        private async Task PopulateListinoOptionsAsync(short selectedListinoId)
        {
            var catalog = await _pricingCatalogService.GetCatalogAsync();
            ViewBag.ListinoOptions = catalog.Listini
                .OrderBy(l => l.Id)
                .Select(l => new SelectListItem
                {
                    Value = l.Id.ToString(CultureInfo.InvariantCulture),
                    Text = catalog.BuildStandardSummary(l.Id),
                    Selected = l.Id == selectedListinoId
                })
                .ToList();
            ViewBag.ListinoAdultLabels = catalog.Listini.ToDictionary(l => l.Id.ToString(CultureInfo.InvariantCulture), l => catalog.BuildStandardSummary(l.Id));
            ViewBag.ListinoKidsLabels = catalog.Listini.ToDictionary(l => l.Id.ToString(CultureInfo.InvariantCulture), l => catalog.BuildKidsSummary(l.Id));
            ViewBag.CreatePriceMap = catalog.Listini.ToDictionary(
                l => l.Id.ToString(CultureInfo.InvariantCulture),
                l => new Dictionary<string, decimal?>
                {
                    ["Adulti|standard|1"] = catalog.GetEntry(PricingEntryCodes.AdultStandard1Hour)?.GetPrice(l.Id),
                    ["Adulti|standard|1.5"] = catalog.GetEntry(PricingEntryCodes.AdultStandard90Minutes)?.GetPrice(l.Id),
                    ["Adulti|standard|2"] = catalog.GetEntry(PricingEntryCodes.AdultStandard2Hours)?.GetPrice(l.Id),
                    ["Adulti|unlimited|1"] = catalog.GetEntry(PricingEntryCodes.AdultUnlimited1Hour)?.GetPrice(l.Id),
                    ["Adulti|unlimited|1.5"] = catalog.GetEntry(PricingEntryCodes.AdultUnlimited90Minutes)?.GetPrice(l.Id),
                    ["Kids|standard|1"] = catalog.GetEntry(PricingEntryCodes.Kids1Hour)?.GetPrice(l.Id),
                    ["Kids|standard|1.5"] = catalog.GetEntry(PricingEntryCodes.Kids90Minutes)?.GetPrice(l.Id),
                    ["Kids|standard|2"] = catalog.GetEntry(PricingEntryCodes.Kids2Hours)?.GetPrice(l.Id),
                    ["Kids|unlimited|1"] = catalog.GetEntry(PricingEntryCodes.Kids1Hour)?.GetPrice(l.Id),
                    ["Kids|unlimited|1.5"] = catalog.GetEntry(PricingEntryCodes.Kids90Minutes)?.GetPrice(l.Id),
                    ["Kids|unlimited|2"] = catalog.GetEntry(PricingEntryCodes.Kids2Hours)?.GetPrice(l.Id)
                });
        }

        private async Task PopulateListinoLabelsAsync()
        {
            var catalog = await _pricingCatalogService.GetCatalogAsync();
            ViewBag.PricingCatalog = catalog;
            ViewBag.ListinoLabels = catalog.Listini.ToDictionary(l => l.Id, l => l.Name);
            ViewBag.CurrentListinoId = catalog.CurrentListinoId;
        }

        private async Task<short> ResolveValidListinoIdAsync(short listinoId)
        {
            var catalog = await _pricingCatalogService.GetCatalogAsync();
            return catalog.Listini.Any(l => l.Id == listinoId) ? listinoId : catalog.CurrentListinoId;
        }

        private static PricingEntry? ResolveAdultStandardPricingEntry(PricingCatalog catalog, double durata)
        {
            if (MatchesDuration(durata, 1.0))
            {
                return catalog.GetEntry(PricingEntryCodes.AdultStandard1Hour);
            }

            if (MatchesDuration(durata, 1.5))
            {
                return catalog.GetEntry(PricingEntryCodes.AdultStandard90Minutes);
            }

            if (MatchesDuration(durata, 2.0))
            {
                return catalog.GetEntry(PricingEntryCodes.AdultStandard2Hours);
            }

            return null;
        }

        private static PricingEntry? ResolveAdultUnlimitedPricingEntry(PricingCatalog catalog, double durata)
        {
            if (MatchesDuration(durata, 1.0))
            {
                return catalog.GetEntry(PricingEntryCodes.AdultUnlimited1Hour);
            }

            if (MatchesDuration(durata, 1.5))
            {
                return catalog.GetEntry(PricingEntryCodes.AdultUnlimited90Minutes);
            }

            return null;
        }

        private static PricingEntry? ResolveKidsPricingEntry(PricingCatalog catalog, Partita partita)
        {
            if (partita.Torneo)
            {
                var tournamentEntry = catalog.GetEntry(PricingEntryCodes.KidsTournament);
                if (tournamentEntry != null && (tournamentEntry.Listino1Price > 0m || tournamentEntry.Listino2Price > 0m))
                {
                    return tournamentEntry;
                }
            }

            if (MatchesDuration(partita.Durata, 1.0))
            {
                return catalog.GetEntry(PricingEntryCodes.Kids1Hour);
            }

            if (MatchesDuration(partita.Durata, 1.5))
            {
                return catalog.GetEntry(PricingEntryCodes.Kids90Minutes);
            }

            if (MatchesDuration(partita.Durata, 2.0))
            {
                return catalog.GetEntry(PricingEntryCodes.Kids2Hours);
            }

            return null;
        }

        private static decimal GetRabbitPrice(PricingCatalog catalog, bool doubleCostume, short listinoId)
        {
            var entry = catalog.GetEntry(doubleCostume ? PricingEntryCodes.RabbitDouble : PricingEntryCodes.RabbitSingle);
            return entry?.GetPrice(listinoId) ?? 0m;
        }

        private static bool MatchesDuration(double actual, double expected) =>
            Math.Abs(actual - expected) < 0.01;

        private void NormalizeDurationModelState(Partita partita)
        {
            if (!Request.HasFormContentType)
                return;

            var rawDuration = Request.Form[nameof(Partita.Durata)].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(rawDuration))
                return;

            var normalizedDuration = rawDuration.Trim().Replace(',', '.');
            if (double.TryParse(normalizedDuration, NumberStyles.Float, CultureInfo.InvariantCulture, out var duration))
            {
                partita.Durata = duration;
                ModelState.Remove(nameof(Partita.Durata));
            }
        }
    }
}
