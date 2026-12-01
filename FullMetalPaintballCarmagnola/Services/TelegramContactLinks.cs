using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Full_Metal_Paintball_Carmagnola.Services;

// Resolve only contact links already authorized by the application.
// Never persist usernames; ordinary wizard messages perform zero extra API calls.
public static class TelegramContactLinks
{
    private const string Prefix="tg://user?id=";
    public static async Task<JsonElement> ResolveAsync(HttpClient http,string apiBase,long community,JsonElement markup,CancellationToken ct)
    {
        if(markup.ValueKind!=JsonValueKind.Object || !markup.TryGetProperty("inline_keyboard",out var keyboard) || keyboard.ValueKind!=JsonValueKind.Array)
            return markup;
        var ids=new HashSet<long>();
        foreach(var row in keyboard.EnumerateArray())
        {
            if(row.ValueKind!=JsonValueKind.Array)continue;
            foreach(var button in row.EnumerateArray())
                if(button.ValueKind==JsonValueKind.Object && button.TryGetProperty("url",out var url) && url.ValueKind==JsonValueKind.String &&
                    ParseId(url.GetString(),out var id))ids.Add(id);
        }
        if(ids.Count==0 || ids.Count>16)return markup;
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMilliseconds(900));
        using var concurrency=new SemaphoreSlim(4);
        async Task<(long Id,string? Username)> Lookup(long id)
        {
            try
            {
                await concurrency.WaitAsync(budget.Token);
                try
                {
                    using var response=await http.PostAsJsonAsync(apiBase+"getChatMember",new{chat_id=community,user_id=id},budget.Token);
                    if(!response.IsSuccessStatusCode)return (id,null);
                    using var doc=JsonDocument.Parse(await response.Content.ReadAsStringAsync(budget.Token));
                    var root=doc.RootElement;
                    if(!root.TryGetProperty("ok",out var ok)||ok.ValueKind!=JsonValueKind.True ||
                        !root.TryGetProperty("result",out var result)||!result.TryGetProperty("user",out var user) ||
                        !user.TryGetProperty("id",out var uid)||!uid.TryGetInt64(out var actual)||actual!=id ||
                        !result.TryGetProperty("status",out var status)||status.GetString() is not ("member" or "administrator" or "creator" or "restricted"))
                        return (id,null);
                    if(status.GetString()=="restricted" && (!result.TryGetProperty("is_member",out var member)||member.ValueKind!=JsonValueKind.True))return (id,null);
                    if(!user.TryGetProperty("username",out var name)||name.ValueKind!=JsonValueKind.String)return (id,null);
                    var username=name.GetString();
                    return (id,username!=null && Regex.IsMatch(username,@"\A[A-Za-z][A-Za-z0-9_]{3,31}\z")?username:null);
                }
                finally{concurrency.Release();}
            }
            catch(Exception ex) when(ex is HttpRequestException or JsonException or OperationCanceledException or InvalidOperationException)
            {ct.ThrowIfCancellationRequested();return (id,null);}
        }
        var results=(await Task.WhenAll(ids.Select(Lookup))).Where(x=>x.Username!=null).ToDictionary(x=>x.Id,x=>x.Username!);
        if(results.Count==0)return markup;
        var parsed=JsonNode.Parse(markup.GetRawText())!.AsObject();
        foreach(var row in parsed["inline_keyboard"]!.AsArray())
        {
            if(row is not JsonArray buttons)continue;
            foreach(var button in buttons)
            {
                if(button is not JsonObject obj || obj["url"] is not JsonValue val || !val.TryGetValue<string>(out var link))continue;
                if(ParseId(link,out var id) && results.TryGetValue(id,out var username))
                    obj["url"]="https://t.me/"+username+"?text="+Uri.EscapeDataString("Ciao! Ti contatto per organizzarci per la partita di paintball.");
            }
        }
        return JsonSerializer.SerializeToElement(parsed);
    }

    private static bool ParseId(string? link,out long id)
    {
        id=0;
        return link!=null && link.StartsWith(Prefix,StringComparison.Ordinal) &&
            long.TryParse(link[Prefix.Length..],NumberStyles.None,CultureInfo.InvariantCulture,out id)&&id>0;
    }
}
