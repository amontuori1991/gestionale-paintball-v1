using Full_Metal_Paintball_Carmagnola.Controllers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Reflection;
internal static class TelegramAdminChecks
{
    public static void Run()
    {
        var type=typeof(TelegramAdminController);
        if(type.GetCustomAttribute<AuthorizeAttribute>()?.Roles!="Admin")throw new Exception("Admin role required");
        if(type.GetCustomAttribute<AllowAnonymousAttribute>()!=null)throw new Exception("Anonymous access");
        foreach(var name in new[]{"Link","Restore","SetBlocked","CancelProposal"})
        {
        var link=type.GetMethod(name)!;
        if(link.GetCustomAttribute<HttpPostAttribute>()==null||link.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>()==null||link.GetCustomAttribute<AllowAnonymousAttribute>()!=null)throw new Exception("Link authorization");
        }
        Console.WriteLine("PASS TG09A: Admin controller role and POST antiforgery metadata.");
    }
}
