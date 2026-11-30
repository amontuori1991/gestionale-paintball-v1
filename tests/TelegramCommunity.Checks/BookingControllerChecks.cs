using System.Security.Claims;
using Full_Metal_Paintball_Carmagnola.Controllers;
using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;

internal static class BookingControllerChecks
{
    private sealed class TestEnvironment:IWebHostEnvironment
    {
        public string EnvironmentName {get;set;}="Development";
        public string ApplicationName {get;set;}="BookingChecks";
        public string WebRootPath {get;set;}="";
        public string ContentRootPath {get;set;}="";
        public IFileProvider WebRootFileProvider {get;set;}=new NullFileProvider();
        public IFileProvider ContentRootFileProvider {get;set;}=new NullFileProvider();
    }
    public static async Task Run(DbContextOptions<TesseramentoDbContext> options)
    {
        void That(bool value,string label){if(!value)throw new Exception(label);}
        var day=new DateTime(2027,2,8,0,0,0,DateTimeKind.Utc); // Monday
        Partita Game(DateTime date,double hour,int id=0)=>new(){Id=id,Data=date,OraInizio=TimeSpan.FromHours(hour),Durata=1.5,Tipo="Adulti",NumeroPartecipanti=8,Nazionalita="ITA",Listino=1};
        PartiteController Controller(TesseramentoDbContext db)
        {
            var c=new PartiteController(db,new ConfigurationBuilder().Build(),null!,null!,new TestEnvironment(),
                new PricingCatalogService(db),new StaffRegistryService(db),null!,null!);
            c.ControllerContext=new ControllerContext{HttpContext=new DefaultHttpContext{User=new ClaimsPrincipal(
                new ClaimsIdentity(new[]{new Claim(ClaimTypes.NameIdentifier,"booking-test"),new Claim(ClaimTypes.Role,"Admin")},"test"))}};
            return c;
        }
        int id;
        await using(var db=new TesseramentoDbContext(options))
        {
            var game=Game(day,10);
            var result=await Controller(db).Create(game);
            That(result is RedirectToActionResult,"Weekday create redirects");
            id=game.Id;
            That(id>0,"Booking persisted");
        }
        int staffCount;
        await using(var db=new TesseramentoDbContext(options))
        {
            staffCount=(await new StaffRegistryService(db).GetStaffAsync()).Count;
            That(staffCount>0,"Staff configured");
            That(await db.AssenzeCalendario.CountAsync(x=>x.Data==day)==1,"Weekday calendar generated");
            That(await db.PresenzaStaff.CountAsync(x=>x.Data==day)==staffCount,"Weekday staff generated");
            That(await db.PresenzaStaff.AllAsync(x=>x.Data!=day||x.Presente==null),"Staff presence left undecided");
            var c=Controller(db);
            var result=await c.Create(Game(day,11.75));
            That(result is ViewResult && c.ModelState.TryGetValue(nameof(Partita.OraInizio),out var error)&&error.Errors.Count>0,"Create collision displayed");
            That(db.Database.CurrentTransaction==null,"Rejected create disposes transaction");
        }
        await using(var db=new TesseramentoDbContext(options))
        {
            That(await db.Partite.CountAsync(x=>x.Data==day)==1,"Rejected create leaves no booking");
            That(await db.PresenzaStaff.CountAsync(x=>x.Data==day)==staffCount,"Rejected create leaves staff unchanged");
            That(await Controller(db).Create(Game(day,12)) is RedirectToActionResult,"Exact margin create accepted");
        }
        await using(var db=new TesseramentoDbContext(options))
        {
            That(await db.AssenzeCalendario.CountAsync(x=>x.Data==day)==1,"Second booking no duplicate calendar");
            That(await db.PresenzaStaff.CountAsync(x=>x.Data==day)==staffCount,"Second booking no duplicate staff");
            var c=Controller(db);
            var result=await c.Edit(id,Game(day,12,id));
            That(result is ViewResult&&c.ModelState.TryGetValue(nameof(Partita.OraInizio),out var error)&&error.Errors.Count>0,"Edit collision displayed");
            That(db.Database.CurrentTransaction==null,"Rejected edit disposes transaction");
        }
        await using(var db=new TesseramentoDbContext(options))
        {
            That((await db.Partite.SingleAsync(x=>x.Id==id)).OraInizio==TimeSpan.FromHours(10),"Rejected edit preserves slot");
        }
        await using(var db=new TesseramentoDbContext(options))
        {
            var input=Game(day,10,id);input.Caparra=25;input.Annotazioni="controller test";
            That(await Controller(db).Edit(id,input) is RedirectToActionResult,"Administrative edit succeeds");
        }
        await using(var db=new TesseramentoDbContext(options))
        {
            var actual=await db.Partite.SingleAsync(x=>x.Id==id);
            That(actual.Caparra==25&&actual.Annotazioni=="controller test"&&actual.OraInizio==TimeSpan.FromHours(10),"Administrative fields persisted, slot intact");
            var saturday=day.AddDays(5);
            That(await Controller(db).Create(Game(saturday,10)) is RedirectToActionResult,"Weekend create succeeds");
            That(!await db.AssenzeCalendario.AnyAsync(x=>x.Data==saturday)&&!await db.PresenzaStaff.AnyAsync(x=>x.Data==saturday),"Weekend no weekday automation");
        }
        Console.WriteLine("PASS TG11E3: actual MVC actions, weekday staff automation, collision ModelState, rollback and administrative edit.");
    }
}
