using Full_Metal_Paintball_Carmagnola.Authorization;
using Full_Metal_Paintball_Carmagnola.Data;
using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

// Dedicated operator command: no web server, worker, seeding or other schema changes.
if(args.Length>0 && args[0]=="--init-telegram-schema")
{
    if(args.Length!=1)
    {
        Console.Error.WriteLine("Unexpected Telegram initialization arguments.");
        Environment.ExitCode=2;
        return;
    }
    Environment.ExitCode=await TelegramSchemaCommand.RunAsync();
    return;
}

var builder = WebApplication.CreateBuilder(args);

var port = Environment.GetEnvironmentVariable("PORT") ?? "8080";
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

// Stringa di connessione dal file appsettings.json
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");

var dataProtectionKeysPath = builder.Configuration["DataProtection:KeysPath"]
    ?? Environment.GetEnvironmentVariable("DATA_PROTECTION_KEYS_PATH")
    ?? (builder.Environment.IsProduction()
        ? "/var/data/DataProtection-Keys"
        : Path.Combine(builder.Environment.ContentRootPath, ".data-protection-keys"));

Directory.CreateDirectory(dataProtectionKeysPath);
builder.Services.AddDataProtection()
    .SetApplicationName("FullMetalPaintballCarmagnola")
    .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeysPath));

// CONFIGURAZIONE POSTGRESQL
builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseNpgsql(connectionString));
builder.Services.AddDatabaseDeveloperPageExceptionFilter();

builder.Services.AddDbContext<TesseramentoDbContext>(options =>
    options.UseNpgsql(connectionString));

// Configura Identity
builder.Services.AddDefaultIdentity<ApplicationUser>(options =>
{
    options.SignIn.RequireConfirmedAccount = true;
})
.AddRoles<IdentityRole>()
.AddEntityFrameworkStores<ApplicationDbContext>();

builder.Services.Configure<TelegramWebhookSettings>(builder.Configuration.GetSection("Telegram"));
builder.Services.AddScoped<TelegramWebhookIngress>();
builder.Services.AddScoped<TelegramAvailabilityService>();
builder.Services.AddScoped<TelegramProposalService>();
builder.Services.AddScoped<TelegramPrivateWizard>();
builder.Services.AddScoped<TelegramParticipationService>();
builder.Services.AddScoped<TelegramExpiryService>();
builder.Services.AddScoped<TelegramConfirmationService>();
builder.Services.AddScoped<TelegramBookingSyncService>();
builder.Services.AddScoped<TelegramModerationService>();
builder.Services.AddScoped<TelegramCancellationService>();
builder.Services.AddScoped<TelegramPrivacyService>();
builder.Services.AddScoped<TelegramOutboxService>(sp =>
{
    // Neon transaction pooling cannot preserve session advisory locks.
    // Keep the existing application connection unchanged.
    var direct = builder.Configuration.GetConnectionString("TelegramDirect")
        ?? throw new InvalidOperationException("Telegram direct connection not configured.");
    var primary = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
    var target = new Npgsql.NpgsqlConnectionStringBuilder(direct);
    var expectedHost = primary.Host!.Replace("-pooler.", ".", StringComparison.OrdinalIgnoreCase);
    if (!string.Equals(target.Host, expectedHost, StringComparison.OrdinalIgnoreCase)
        || target.Host!.Contains("-pooler.", StringComparison.OrdinalIgnoreCase)
        || !string.Equals(target.Database, primary.Database, StringComparison.Ordinal)
        || target.Port != primary.Port)
        throw new InvalidOperationException("Telegram direct connection target mismatch.");
    target.Pooling = false;
    var db = new TesseramentoDbContext(new DbContextOptionsBuilder<TesseramentoDbContext>()
        .UseNpgsql(target.ConnectionString).Options);
    return new TelegramOutboxService(db, sp.GetRequiredService<ITelegramDelivery>(),
        sp.GetRequiredService<TimeProvider>(), ownsContext: true, logger: sp.GetRequiredService<ILogger<TelegramOutboxService>>());
});
builder.Services.AddHttpClient<ITelegramDelivery,TelegramDelivery>(client =>
{
    client.Timeout=TimeSpan.FromSeconds(8);
}).RemoveAllLoggers();
builder.Services.AddSingleton<TelegramOutboxWakeup>();
builder.Services.AddHostedService<TelegramCommunityWorker>();
builder.Services.AddHttpClient<ITelegramMembership, TelegramMembership>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(8);
}).RemoveAllLoggers();
builder.Services.AddControllersWithViews();
builder.Services.AddRazorPages();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<PhotoWatermarker>();
builder.Services.AddSingleton<IPhotoStorage, R2PhotoStorage>();
builder.Services.AddScoped<PhotoAlbumService>();
builder.Services.AddScoped<TournamentRegistrationService>();
builder.Services.AddHttpClient<WeatherForecastService>();
builder.Services.AddScoped<AcsiOdsExportService>();
builder.Services.AddScoped<PricingCatalogService>();
builder.Services.AddScoped<CompanyProfileService>();
builder.Services.AddSingleton<FlyerRenderer>();
builder.Services.AddSingleton<GiftVoucherRenderer>();
builder.Services.AddScoped<StaffRegistryService>();
builder.Services.AddTransient<IEmailService, EmailSender>();
builder.Services.AddTransient<IEmailSender, EmailSender>(); // Fondamentale per Identity


// Autorizzazioni basate su Feature
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<IAuthorizationHandler, FeatureAuthorizationHandler>();

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("Buoni regalo", policy => policy.Requirements.Add(new FeatureRequirement("Buoni regalo")));
    options.AddPolicy("Tesserati", policy =>
        policy.Requirements.Add(new FeatureRequirement("Tesserati")));
    options.AddPolicy("Prenotazioni", policy =>
        policy.Requirements.Add(new FeatureRequirement("Prenotazioni")));
    options.AddPolicy("Caparre", policy =>
        policy.Requirements.Add(new FeatureRequirement("Caparre")));
    options.AddPolicy("Presenze Staff", policy =>
        policy.Requirements.Add(new FeatureRequirement("Presenze Staff")));
    options.AddPolicy("Gestione Utenti", policy =>
        policy.Requirements.Add(new FeatureRequirement("Gestione Utenti")));
    options.AddPolicy("Statistiche", policy =>
        policy.Requirements.Add(new FeatureRequirement("Statistiche")));
    options.AddPolicy("Prezzi", policy =>
        policy.Requirements.Add(new FeatureRequirement("Prezzi")));
    options.AddPolicy("Calendario Assenze", policy =>
        policy.Requirements.Add(new FeatureRequirement("Calendario Assenze")));
    options.AddPolicy("ACSI", policy =>
        policy.Requirements.Add(new FeatureRequirement("ACSI")));
    options.AddPolicy("ToDoList", policy =>
        policy.Requirements.Add(new FeatureRequirement("ToDoList")));
    options.AddPolicy("Movimenti", policy =>
        policy.Requirements.Add(new FeatureRequirement("Movimenti")));
    options.AddPolicy("Spese", policy =>
    policy.Requirements.Add(new FeatureRequirement("Spese")));
    options.AddPolicy("Sondaggi", policy =>
    policy.Requirements.Add(new FeatureRequirement("Sondaggi")));
    options.AddPolicy("Lavaggi", policy =>
    policy.Requirements.Add(new FeatureRequirement("Lavaggi")));
    options.AddPolicy("Disponibilita Campo", policy =>
        policy.Requirements.Add(new FeatureRequirement("Disponibilita Campo")));
    options.AddPolicy("NewsLetter", policy =>
        policy.Requirements.Add(new FeatureRequirement("NewsLetter")));
    options.AddPolicy("Bonus Pool", policy =>
        policy.Requirements.Add(new FeatureRequirement("Bonus Pool")));

});

// Cookie di autenticazione
builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/Identity/Account/Login";
    options.AccessDeniedPath = "/AccessDenied/Custom";
    options.ExpireTimeSpan = TimeSpan.FromDays(365);
    options.SlidingExpiration = true;
    options.Cookie.HttpOnly = true;
    options.Cookie.Name = "FullMetalPaintball.Auth";
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = builder.Environment.IsProduction()
        ? CookieSecurePolicy.Always
        : CookieSecurePolicy.SameAsRequest;
});

var app = builder.Build();

// Pipeline
if (app.Environment.IsDevelopment())
{
    app.UseMigrationsEndPoint();
}
else
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
var staticFileContentTypeProvider = new FileExtensionContentTypeProvider();
staticFileContentTypeProvider.Mappings[".geojson"] = "application/geo+json";
app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = staticFileContentTypeProvider
});
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Dashboard}/{action=Index}/{id?}");

app.MapControllers();
app.MapRazorPages();

// SEED iniziale ruoli e dati
// SEED iniziale ruoli e dati
using (var scope = app.Services.CreateScope())
{
    var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
    var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    var dbContext = scope.ServiceProvider.GetRequiredService<TesseramentoDbContext>();
    await AmichevoliSchema.EnsureAsync(dbContext);
    await GiftVoucherSchema.EnsureAsync(dbContext);
    await TorneoSchema.EnsureAsync(dbContext);
    await dbContext.Database.ExecuteSqlRawAsync(@"
        CREATE TABLE IF NOT EXISTS ""AppSettings"" (
            ""Key"" character varying(100) NOT NULL,
            ""Value"" text NULL,
            CONSTRAINT ""PK_AppSettings"" PRIMARY KEY (""Key"")
        );
        ALTER TABLE ""AppSettings"" ALTER COLUMN ""Value"" TYPE text;
        ALTER TABLE ""Partite"" ADD COLUMN IF NOT EXISTS ""NomeRiferimento"" text NULL;
        ALTER TABLE ""Partite"" ADD COLUMN IF NOT EXISTS ""PrefissoTelefonoRiferimento"" text NULL;
        ALTER TABLE ""Partite"" ADD COLUMN IF NOT EXISTS ""TelefonoRiferimento"" text NULL;
        ALTER TABLE ""CampoChiusure"" ADD COLUMN IF NOT EXISTS ""OraInizio"" time without time zone NULL;
        ALTER TABLE ""CampoChiusure"" ADD COLUMN IF NOT EXISTS ""OraFine"" time without time zone NULL;
        CREATE TABLE IF NOT EXISTS ""PhotoAlbums"" (
            ""PartitaId"" integer PRIMARY KEY REFERENCES ""Partite"" (""Id"") ON DELETE CASCADE,
            ""Token"" uuid NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ""IX_PhotoAlbums_Token"" ON ""PhotoAlbums"" (""Token"");
        CREATE TABLE IF NOT EXISTS ""FieraSportLeads"" (
            ""Id"" SERIAL PRIMARY KEY,
            ""Email"" character varying(255) NOT NULL,
            ""NomeCognome"" character varying(120) NOT NULL,
            ""PrivacyAccepted"" boolean NOT NULL,
            ""LiabilityAccepted"" boolean NOT NULL,
            ""EventCode"" character varying(80) NOT NULL DEFAULT 'FieraSportCarmagnola2026',
            ""CreatedAtUtc"" timestamp without time zone NOT NULL,
            ""IpAddress"" text NULL,
            ""UserAgent"" text NULL
        );
        ALTER TABLE ""FieraSportLeads"" ADD COLUMN IF NOT EXISTS ""Email"" character varying(255) NOT NULL DEFAULT '';
        ALTER TABLE ""FieraSportLeads"" ADD COLUMN IF NOT EXISTS ""NomeCognome"" character varying(120) NOT NULL DEFAULT '';
        ALTER TABLE ""FieraSportLeads"" ADD COLUMN IF NOT EXISTS ""PrivacyAccepted"" boolean NOT NULL DEFAULT FALSE;
        ALTER TABLE ""FieraSportLeads"" ADD COLUMN IF NOT EXISTS ""LiabilityAccepted"" boolean NOT NULL DEFAULT FALSE;
        ALTER TABLE ""FieraSportLeads"" ADD COLUMN IF NOT EXISTS ""EventCode"" character varying(80) NOT NULL DEFAULT 'FieraSportCarmagnola2026';
        ALTER TABLE ""FieraSportLeads"" ADD COLUMN IF NOT EXISTS ""CreatedAtUtc"" timestamp without time zone NOT NULL DEFAULT (NOW() AT TIME ZONE 'UTC');
        ALTER TABLE ""FieraSportLeads"" ADD COLUMN IF NOT EXISTS ""IpAddress"" text NULL;
        ALTER TABLE ""FieraSportLeads"" ADD COLUMN IF NOT EXISTS ""UserAgent"" text NULL;
        ALTER TABLE ""FieraSportLeads"" ALTER COLUMN ""Email"" DROP DEFAULT;
        ALTER TABLE ""FieraSportLeads"" ALTER COLUMN ""NomeCognome"" DROP DEFAULT;
        ALTER TABLE ""FieraSportLeads"" ALTER COLUMN ""PrivacyAccepted"" DROP DEFAULT;
        ALTER TABLE ""FieraSportLeads"" ALTER COLUMN ""LiabilityAccepted"" DROP DEFAULT;
        ALTER TABLE ""FieraSportLeads"" ALTER COLUMN ""CreatedAtUtc"" DROP DEFAULT;
        CREATE INDEX IF NOT EXISTS ""IX_FieraSportLeads_EventCode_Email""
            ON ""FieraSportLeads"" (""EventCode"", ""Email"");");

    string[] roles = { "Admin", "Staff" };

    foreach (var role in roles)
    {
        if (!await roleManager.RoleExistsAsync(role))
            await roleManager.CreateAsync(new IdentityRole(role));
    }

    var adminEmail = "alexmontuori1991@gmail.com";
    var adminUser = await userManager.FindByEmailAsync(adminEmail);
    if (adminUser != null && !await userManager.IsInRoleAsync(adminUser, "Admin"))
    {
        await userManager.AddToRoleAsync(adminUser, "Admin");
    }

    if (!await dbContext.Topics.AnyAsync())
    {
        var topics = new List<Topic>
        {
            new Topic { Name = "Container" },
            new Topic { Name = "Ostacoli" },
            new Topic { Name = "Fucili" }
        };
        await dbContext.Topics.AddRangeAsync(topics);
        await dbContext.SaveChangesAsync();
    }
}

// Imposta lingua italiana globale
var cultureInfo = new System.Globalization.CultureInfo("it-IT");
System.Globalization.CultureInfo.DefaultThreadCurrentCulture = cultureInfo;
System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = cultureInfo;

app.Run();

