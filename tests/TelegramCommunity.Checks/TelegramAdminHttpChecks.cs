using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Full_Metal_Paintball_Carmagnola.Controllers;
using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

internal static class TelegramAdminHttpChecks
{
    // Test-only authentication scheme. Never registered by production Program.cs.
    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options,ILoggerFactory logger,UrlEncoder encoder)
        :AuthenticationHandler<AuthenticationSchemeOptions>(options,logger,encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var role=Request.Headers["X-Test-Role"].ToString();
            if(string.IsNullOrEmpty(role))return Task.FromResult(AuthenticateResult.NoResult());
            var claims=new[]{new Claim(ClaimTypes.NameIdentifier,"http-test-user"),new Claim(ClaimTypes.Role,role)};
            var principal=new ClaimsPrincipal(new ClaimsIdentity(claims,Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal,Scheme.Name)));
        }
    }

    private sealed class InspectViews:Microsoft.AspNetCore.Mvc.Filters.IResultFilter
    {
        public void OnResultExecuting(Microsoft.AspNetCore.Mvc.Filters.ResultExecutingContext context)
        {
            if(context.Result is Microsoft.AspNetCore.Mvc.ViewResult view)
            {
                if(view.Model is TelegramAdminPage page)
                    context.Result=new Microsoft.AspNetCore.Mvc.ContentResult{Content=page.Ready?"ready":"not-ready"};
                else if(view.Model is IReadOnlyList<TelegramAdminUser> users)
                    context.Result=new Microsoft.AspNetCore.Mvc.ContentResult{Content="users:"+users.Count};
            }
        }
        public void OnResultExecuted(Microsoft.AspNetCore.Mvc.Filters.ResultExecutedContext context){}
    }

    public static async Task Run(DbContextOptions<TesseramentoDbContext> options)
    {
        void That(bool value,string label){if(!value)throw new Exception(label);}
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Development",ApplicationName=typeof(TelegramAdminController).Assembly.GetName().Name});
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        // Inspect real view results without depending on the production Identity-backed shared layout.
        builder.Services.AddControllersWithViews(o=>o.Filters.Add(new InspectViews())).AddApplicationPart(typeof(TelegramAdminController).Assembly);
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions,TestAuth>("test",_=>{});
        builder.Services.AddAuthorization();
        builder.Services.AddScoped(_=>new TesseramentoDbContext(options));
        builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
        builder.Services.Configure<TelegramWebhookSettings>(s=>s.Enabled=false);
        builder.Services.AddScoped<TelegramConfirmationService>();
        builder.Services.AddScoped<TelegramBookingSyncService>();
        builder.Services.AddScoped<TelegramModerationService>();
        builder.Services.AddScoped<TelegramCancellationService>();
        await using var app=builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllerRoute("default","{controller=Home}/{action=Index}/{id?}");
        // Obtain genuine MVC antiforgery tokens under the same test identity.
        app.MapGet("/_test/antiforgery",(HttpContext context,Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery)=>
            Results.Text(antiforgery.GetAndStoreTokens(context).RequestToken!)).RequireAuthorization();
        await app.StartAsync();
        try
        {
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false,UseCookies=true}){BaseAddress=new Uri(address)};
            async Task<HttpStatusCode> Request(string method,string path,string? role,string? token=null)
            {
                using var req=new HttpRequestMessage(new HttpMethod(method),path);
                if(role!=null)req.Headers.Add("X-Test-Role",role);
                if(method=="POST")req.Content=new FormUrlEncodedContent(token==null?new Dictionary<string,string>():new Dictionary<string,string>{{"__RequestVerificationToken",token}});
                using var response=await client.SendAsync(req);
                return response.StatusCode;
            }
            var posts=new[]{"Link","Restore","SetBlocked","CancelProposal"};
            foreach(var role in new string?[]{null,"Staff","User"})
            {
                var expected=role==null?HttpStatusCode.Unauthorized:HttpStatusCode.Forbidden;
                foreach(var action in new[]{"Index","Users"})
                    That(await Request("GET","/TelegramAdmin/"+action,role)==expected,"GET denied: "+action+" "+role);
                foreach(var action in posts)
                    That(await Request("POST","/TelegramAdmin/"+action,role)==expected,"POST denied: "+action+" "+role);
            }
            foreach(var action in posts)
                That(await Request("POST","/TelegramAdmin/"+action,"Admin")==HttpStatusCode.BadRequest,"Admin missing antiforgery: "+action);
            using var tokenRequest=new HttpRequestMessage(HttpMethod.Get,"/_test/antiforgery");
            tokenRequest.Headers.Add("X-Test-Role","Admin");
            using var tokenResponse=await client.SendAsync(tokenRequest);
            tokenResponse.EnsureSuccessStatusCode();
            var token=await tokenResponse.Content.ReadAsStringAsync();
            foreach(var action in posts)
                That(await Request("POST","/TelegramAdmin/"+action,"Admin",token)==HttpStatusCode.NotFound,"Disabled feature POST: "+action);
            That(await Request("GET","/TelegramAdmin/Users","Admin")==HttpStatusCode.NotFound,"Disabled user lookup");
            var settings=app.Services.GetRequiredService<IOptions<TelegramWebhookSettings>>().Value;
            settings.Enabled=true;settings.WebhookSecret=new string('x',48);settings.CommunityChatId=-10001;settings.StaffChatId=-10002;
            async Task<string> ViewBody(string action)
            {
                using var req=new HttpRequestMessage(HttpMethod.Get,"/TelegramAdmin/"+action);
                req.Headers.Add("X-Test-Role","Admin");
                using var response=await client.SendAsync(req);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsStringAsync();
            }
            That(await ViewBody("Index")=="ready","Enabled schema: Admin index");
            That((await ViewBody("Users")).StartsWith("users:"),"Enabled schema: Admin users");
            foreach(var action in posts)
                That(await Request("POST","/TelegramAdmin/"+action,"Admin",token)==HttpStatusCode.Redirect,"Enabled Admin POST reaches action: "+action);
            // Rename only the Telegram schema inside the dedicated disposable test database.
            await using(var db=new TesseramentoDbContext(options))
            {
                await db.Database.ExecuteSqlRawAsync("ALTER SCHEMA telegram_community RENAME TO telegram_community_http_test");
                try
                {
                    That(await ViewBody("Index")=="not-ready","Missing schema: controlled index");
                    That(await Request("GET","/TelegramAdmin/Users","Admin")==HttpStatusCode.NotFound,"Missing schema: users denied");
                    foreach(var action in posts)
                        That(await Request("POST","/TelegramAdmin/"+action,"Admin",token)==HttpStatusCode.NotFound,"Missing schema POST denied: "+action);
                    await db.Database.OpenConnectionAsync();
                    await using var cmd=new Npgsql.NpgsqlCommand("SELECT to_regnamespace('telegram_community') IS NULL",(Npgsql.NpgsqlConnection)db.Database.GetDbConnection());
                    That((bool)(await cmd.ExecuteScalarAsync())!,"No automatic schema creation");
                }
                finally{await db.Database.ExecuteSqlRawAsync("ALTER SCHEMA telegram_community_http_test RENAME TO telegram_community");}
            }
            Console.WriteLine("PASS TG11G2: enabled Admin view models and POST routes, missing schema fail-closed without schema creation.");
            Console.WriteLine("PASS TG11G1: real HTTP authorization, denied anonymous/Staff/User GET and POST, Admin antiforgery and disabled feature gates.");
        }
        finally{await app.StopAsync();}
    }
}
