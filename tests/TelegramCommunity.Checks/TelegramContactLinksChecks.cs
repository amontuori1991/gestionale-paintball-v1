using System.Net;
using System.Text;
using System.Text.Json;
using Full_Metal_Paintball_Carmagnola.Services;

internal static class TelegramContactLinksChecks
{
    private sealed class Api:HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            using var json=JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
            var id=json.RootElement.GetProperty("user_id").GetInt64();
            var response=id switch
            {
                11=>"""{"ok":true,"result":{"status":"member","user":{"id":11,"username":"Valid_Player"}}}""",
                12=>"""{"ok":true,"result":{"status":"member","user":{"id":12}}}""",
                13=>"""{"ok":true,"result":{"status":"member","user":{"id":99,"username":"Wrong_Player"}}}""",
                14=>"""{"ok":true,"result":{"status":"left","user":{"id":14,"username":"Former_Player"}}}""",
                _=>"""{"ok":false}"""
            };
            return new(HttpStatusCode.OK){Content=new StringContent(response,Encoding.UTF8,"application/json")};
        }
    }
    public static async Task Run()
    {
        void That(bool b,string label){if(!b)throw new Exception(label);}
        var api=new Api();
        using var http=new HttpClient(api);
        using var input=JsonDocument.Parse("""
            {"inline_keyboard":[[{"text":"Player 11","url":"tg://user?id=11"},{"text":"Repeat","url":"tg://user?id=11"}],[{"text":"No username","url":"tg://user?id=12"},{"text":"Wrong ID","url":"tg://user?id=13"},{"text":"Left","url":"tg://user?id=14"}],[{"text":"Back","callback_data":"menu:home"},{"text":"Join","url":"https://t.me/FullMetalPaintballBot?start=partite"}]]}
            """);
        var result=await TelegramContactLinks.ResolveAsync(http,"https://api.telegram.org/bottest/",-10001,input.RootElement,default);
        var rows=result.GetProperty("inline_keyboard");
        That(rows[0][0].GetProperty("url").GetString()!.StartsWith("https://t.me/Valid_Player?text="),"Direct chat link");
        That(rows[0][1].GetProperty("url").GetString()==rows[0][0].GetProperty("url").GetString(),"Duplicate resolves once");
        That(rows[1][0].GetProperty("url").GetString()=="tg://user?id=12","Missing username fallback");
        That(rows[1][1].GetProperty("url").GetString()=="tg://user?id=13","Identity mismatch fallback");
        That(rows[1][2].GetProperty("url").GetString()=="tg://user?id=14","Membership mismatch fallback");
        That(rows[2][0].GetProperty("callback_data").GetString()=="menu:home","Callback preserved");
        That(rows[2][1].GetProperty("url").GetString()=="https://t.me/FullMetalPaintballBot?start=partite","Other URL preserved");
        That(api.Calls==4,"One lookup per distinct contact");
        await TelegramContactLinks.ResolveAsync(http,"https://api.telegram.org/bottest/",-10001,JsonSerializer.SerializeToElement(new{inline_keyboard=new[]{new[]{new{text="Menu",callback_data="menu:home"}}}}),default);
        That(api.Calls==4,"Ordinary wizard uses no extra requests");
        Console.WriteLine("PASS TG14: username links, profile fallback, identity check, dedupe and ordinary wizard fast path.");
    }
}
