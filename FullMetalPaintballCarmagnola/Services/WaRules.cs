using System.Globalization;
using System.Text.RegularExpressions;

namespace Full_Metal_Paintball_Carmagnola.Services;

public sealed record WaEvent(long Seq,int Game,string Kind,string State,string Actor,
    DateTimeOffset Recorded,DateTimeOffset? Sent,DateTimeOffset? Due,DateTimeOffset? Wake,
    string? Lang,int? Revision,long? Correction,Guid? Operation=null,string[]? Included=null);

public sealed record WaGame(int Id, DateTime Data, TimeSpan Time, double Hours, string? Name,
    string? Prefix,string? Phone,string Language,int Players,int Members,string? Formula,
    decimal Amount,bool Paid,string? Method,bool Deleted,Guid? Album,bool Legacy,
    DateTimeOffset Activated,string Stamp,string? Refund=null);

public sealed record WaItem(string Kind,string State,string Reason,int Rank,DateTimeOffset? At,WaEvent? Last);
public sealed class WaRules(IConfiguration config)
{
    public static readonly TimeZoneInfo Rome=TimeZoneInfo.FindSystemTimeZoneById("Europe/Rome");
    public static DateTime Local(DateTimeOffset t)=>TimeZoneInfo.ConvertTime(t,Rome).DateTime;
    public static DateTimeOffset? Instant(DateTime wall)
    {
        wall=DateTime.SpecifyKind(wall,DateTimeKind.Unspecified);
        return Rome.IsInvalidTime(wall)||Rome.IsAmbiguousTime(wall) ? null :
            new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(wall,Rome));
    }
    public static DateTimeOffset? Parse(string? wall)=>DateTime.TryParseExact(wall,"yyyy-MM-ddTHH:mm",
        CultureInfo.InvariantCulture,DateTimeStyles.None,out var date)?Instant(date):null;
    public static DateTimeOffset Deadline(DateTimeOffset sent,DateTimeOffset start)
        => sent.AddHours(36)<start?sent.AddHours(36):start;

    public static string Duration(double hours,bool english)
    {
        int total=(int)Math.Round(hours*60), h=total/60, m=total%60;
        var parts=new List<string>();
        if(h>0)parts.Add(h+(english?h==1?" hour":" hours":h==1?" ora":" ore"));
        if(m>0)parts.Add(m+(english?m==1?" minute":" minutes":m==1?" minuto":" minuti"));
        return string.Join(english?" and ":" e ",parts);
    }

    public static string Number(string? prefix,string? phone)
    {
        static string Strip(string? s)=>Regex.Replace(s??"","[ ()\\-.]","");
        var code=Regex.Replace(Strip(prefix),@"^(\+|00)","");
        var local=Strip(phone);
        if(local.StartsWith('+')||local.StartsWith("00"))
        {
            var full=Regex.Replace(local,@"^(\+|00)","");
            if(!full.StartsWith(code,StringComparison.Ordinal))return "";
            local=full[code.Length..];
        }
        if(!Controllers.PartiteController.IsKnownPrefix(code)||!Regex.IsMatch(code,"^[1-9][0-9]{0,2}$")||!Regex.IsMatch(local,"^[0-9]{6,14}$")
            ||(code+local).Length is <8 or >15 ||local.All(c=>c=='0'))return "";
        if(code=="39"&&!Regex.IsMatch(local,"^(3[0-9]{8,9}|0[0-9]{5,10})$"))return "";
        if(code=="44"&&(local.StartsWith('0')||local.Length is <9 or >10))return "";
        return code+local;
    }
    public static readonly string[] Kinds=["request","soon","late","paid","bank-transfer","chat","summary","link",
        "photos","review","members-reminder","reminder","short","weather","clear","rainout","date","time","players","customer","club"];
    public static bool Finance(string k)=>k is "request" or "soon" or "late" or "paid" or "bank-transfer" or "customer" or "club" or "rainout" or "short" or "summary";
    public static bool Media(string k)=>k is "photos" or "review";
    int Window(string key,int fallback)=>Math.Clamp(config.GetValue("WA1:"+key,fallback),1,168);
    // A correction starts a new request lineage. The full audit is read separately.
    public static Dictionary<string,WaEvent> Current(Dictionary<string,WaEvent> events)
    {
        var request=events.GetValueOrDefault("request");
        if(!events.Values.Any(e=>Obsolete(e)))return events;
        return events.Where(x=>!Obsolete(x.Value)).ToDictionary(x=>x.Key,x=>x.Value);
        bool Obsolete(WaEvent e)=>e.Kind is "soon" or "late" &&
            (request?.State!="sent"||request.Due==null||e.Seq<=request.Seq);
    }

    public static bool ReviewRequested(Dictionary<string,WaEvent> history)
    {
        var review=history.GetValueOrDefault("review");
        var photos=history.GetValueOrDefault("photos");
        // WA1 and WA1.1 always included the request in the official album text.
        return review?.State=="sent" || (photos?.State=="sent" &&
            (photos.Included==null||photos.Included.Contains("review")) && (review?.Seq??0)<=photos.Seq);
    }

    public sealed record Plan(bool Conflict,WaEvent? Previous,string Deposit,DateTimeOffset? Start,DateTimeOffset? Due,
        List<WaItem> Items,List<string> Manual,bool Shortened,bool Ended);
    public Plan Build(WaGame g,Dictionary<string,WaEvent> history,DateTimeOffset now,
        bool money,bool media,bool? photos)
    {
        history=Current(history);
        var wall=g.Data.Date+g.Time;
        var start=Instant(wall);
        var future=start>now;
        var ended=start?.AddHours(g.Hours)<=now && g.Hours>0;
        var date=Local(now).Date;
        var recent=wall.Date>=Local(g.Activated).Date && wall.Date>=date.AddDays(-7);
        var request=history.GetValueOrDefault("request");
        var due=request?.Due;
        var conflict=money&&!g.Deleted&&!g.Paid&&g.Amount>0&&due>start;
        var manual=new List<string>{"chat"};
        var items=new List<WaItem>();
        void Add(string kind,string reason,int rank,DateTimeOffset? at)
        {
            var last=history.GetValueOrDefault(kind);
            var state=last?.State=="later"&&last.Wake<=now?"open":last?.State??"open";
            items.Add(new(kind,state,reason,rank,at,last));
            if(!manual.Contains(kind))manual.Add(kind);
        }
        var deposit=g.Deleted?"Annullata":g.Amount==0&&!g.Paid?"Nessuna caparra":
            g.Amount<=0?"Da verificare":g.Paid?"Confermata":
            conflict?"Termine da verificare":!future?"Da verificare":due==null?g.Legacy?"Richiesta da verificare":"Da richiedere":
            due<=now?"Scaduta":due<=now.AddHours(Window("DepositHours",6))?"In scadenza":"Richiesta";
        if(g.Deleted)
        {
            if(money)manual.AddRange(["customer","club","rainout"]);
        }
        else
        {
            if(money && g.Amount>0)
            {
                if(g.Paid)
                {
                    if(future||ended)manual.Add("paid");
                    if((future||recent)&&(future||ended)&&(!g.Legacy||request?.Sent!=null))
                        Add("paid","Pagamento registrato · conferma ricezione",2,start);
                }
                else if(conflict)
                {
                    items.Add(new("verify","open","Inizio anticipato rispetto al termine comunicato. Verifica nello storico. Solleciti sospesi.",0,start,request));
                }
                else if(future)
                {
                    if(g.Method=="Bonifico Bancario")manual.Add("bank-transfer");
                    if(due==null)Add("request",g.Legacy?"Richiesta da verificare":"Richiedi la caparra",2,start);
                    else if(due<=now)Add("late","Termine superato · decidi come procedere",0,due);
                    else if(deposit=="In scadenza")Add("soon","Ricorda la scadenza",1,due);
                }
            }
            if(future)
            {
                manual.AddRange(["link","weather","date","time","players"]);
                if(money)manual.AddRange(["summary","short"]);
                manual.Add("clear");
                if(g.Players>g.Members)
                {
                    manual.Add("members-reminder");
                    if(start<=now.AddHours(Window("MembershipHours",24)))
                        Add("members-reminder",$"Mancano {g.Players-g.Members} tesseramenti",1,start);
                }
                manual.Add("reminder");
                if(start<=now.AddHours(Window("ReminderHours",24)))Add("reminder","Ricorda orario e arrivo",1,start);
            }
            if(media&&ended)
            {
                if(photos==true)
                {
                    manual.Add("photos");
                    if(recent)Add("photos","Album verificato · foto disponibili",3,start);
                }
                manual.Add("review");
                if(recent && wall.Date.AddDays(Math.Clamp(config.GetValue("WA1:ReviewDays",1),1,7))<=date
                    && photos==false && !ReviewRequested(history))
                    Add("review","Verifica che si sia giocato e chiedi un parere",4,start);
            }
        }
        foreach(var last in history.Values.Where(x=>!items.Any(i=>i.Kind==x.Kind)))
        {
            // Inactive reminders belong only in the append-only audit.
            if(last.Kind is "soon" or "late" && (g.Paid||g.Deleted||conflict||g.Amount<=0))continue;
            items.Add(new(last.Kind,last.State=="later"&&last.Wake<=now&&manual.Contains(last.Kind)?"open":last.State,
                manual.Contains(last.Kind)?"Attività manuale":"Solo storico",5,last.Wake,last));
        }
        return new(conflict,history.Values.Where(h=>h.State=="sent").MaxBy(h=>h.Seq),deposit,start,due,items,manual,start<now.AddHours(36),ended);
    }
}
