using Full_Metal_Paintball_Carmagnola.Authorization;
using System.Data;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Full_Metal_Paintball_Carmagnola.Models;
using Full_Metal_Paintball_Carmagnola.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Full_Metal_Paintball_Carmagnola.Controllers;

[Authorize(Policy="Prenotazioni"), AutoValidateAntiforgeryToken]
[ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
public sealed class ComunicazioniController(TesseramentoDbContext db,IConfiguration config,
    IAuthorizationService auth,IDataProtectionProvider keys,IPhotoStorage storage) : Controller
{
    readonly WaRules rules=new(config);
    readonly IDataProtector tickets=keys.CreateProtector("WA1.draft.v2");
    string Actor=>User.FindFirstValue(ClaimTypes.NameIdentifier)!;
    bool money;
    bool Media=>User.IsInRole("Admin")||User.IsInRole("Staff");
    bool Allowed(string k)=>WaRules.Kinds.Contains(k)&&(!WaRules.Finance(k)||money)&&(!WaRules.Media(k)||Media);
    const string Changed="Dati cambiati o azione già registrata. Aggiorna il Centro e verifica lo storico.";
    public override async Task OnActionExecutionAsync(ActionExecutingContext context,ActionExecutionDelegate next)
    {
        Response.Headers["Referrer-Policy"]="no-referrer";
        if(!config.GetValue<bool>("WA1:Enabled")||string.IsNullOrEmpty(Actor)){context.Result=NotFound();return;}
        if(!await FeatureAccess.CanOpenCenterAsync(HttpContext)){context.Result=Forbid();return;}
        if(!ModelState.IsValid){context.Result=BadRequest("Controlla i valori inseriti.");return;}
        money=(await auth.AuthorizeAsync(User,"Caparre")).Succeeded;
        var result=await next();
        if(result.Exception is PostgresException pg && pg.SqlState is "42P01" or "42703" or "40001" or "23505" or "40P01")
        {
            result.ExceptionHandled=true;
            result.Result=pg.SqlState is "42P01" or "42703"?StatusCode(503,"Centro non installato. Usa le azioni di Partite."):Conflict(Changed);
        }
    }

    [HttpGet] public IActionResult Index(int? id)
    {
        ViewData["Game"]=id;
        ViewData["Money"]=money;
        ViewData["Demo"]=WaLinks.Demo(Request);
        ViewData["Media"]=Media;
        return View();
    }

    string GamesSql=>$"""
        SELECT p."Id", p."Data",p."OraInizio" AS "Time", p."Durata" AS "Hours",
          coalesce(nullif(trim(p."NomeRiferimento"),''),p."Riferimento") AS "Name",
          p."PrefissoTelefonoRiferimento" AS "Prefix",p."TelefonoRiferimento" AS "Phone",
          p."Nazionalita" AS "Language",p."NumeroPartecipanti" AS "Players",
          (SELECT count(*)::int FROM "Tesseramenti" m WHERE m."PartitaId"=p."Id") AS "Members",
          p."Tipo" AS "Formula",p."Caparra" AS "Amount",p."CaparraConfermata" AS "Paid",
          p."MetodoPagamentoCaparra" AS "Method",p."IsDeleted" AS "Deleted",
          a."Token" AS "Album",p."Id"<=c.last_old AS "Legacy",c.activated AS "Activated",
          p.xmin::text AS "Stamp",
          {(money ? "CASE WHEN p.\"IsDeleted\" THEN p.\"Rimborso\" END" : "NULL::text")} AS "Refund"
        FROM "Partite" p CROSS JOIN wa1_config c LEFT JOIN "PhotoAlbums" a ON a."PartitaId"=p."Id"
        """;
    const string Fields="""
        seq AS "Seq",game AS "Game",kind AS "Kind",state AS "State",actor AS "Actor",
        recorded AS "Recorded",sent AS "Sent",due AS "Due",wake AS "Wake",
        lang AS "Lang",revision AS "Revision",correction AS "Correction",
        operation_id AS "Operation",included AS "Included"
        """;
    async Task<Dictionary<int,Dictionary<string,WaEvent>>> Latest(int[] ids)
    {
        var rows=await db.Database.SqlQueryRaw<WaEvent>("SELECT DISTINCT ON (game,kind) "+Fields+
            " FROM wa1_event WHERE game=ANY({0}) ORDER BY game,kind,seq DESC",(object)ids).ToListAsync();
        return rows.Where(e=>Allowed(e.Kind)).GroupBy(x=>x.Game).ToDictionary(x=>x.Key,x=>WaRules.Current(x.ToDictionary(y=>y.Kind)));
    }
    sealed record Card(WaGame G,WaRules.Plan Plan,string Version,string? Warning,string[] LastKinds,bool Requested);
    static string AlbumStamp(Guid? album)=>album is Guid id
        ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(id.ToByteArray())) : "-";

    async Task<bool?> Available(Guid token)
    {
        if(token==Guid.Empty||!storage.Configured)return null;
        try
        {
            var photos=await storage.List(token,HttpContext.RequestAborted);
            return photos.Any(p=>p.IsAvailable(DateTimeOffset.UtcNow));
        }
        catch(Exception) when(!HttpContext.RequestAborted.IsCancellationRequested){return null;}
    }
    Card Project(WaGame g,Dictionary<string,WaEvent> history,DateTimeOffset now,bool? photos=null)
    {
        string? warning=null;
        if(!g.Album.HasValue)photos=false;
        var plan=rules.Build(g,history,now,money,Media,photos);
        if(plan.Start==null)warning="Orario ambiguo o inesistente. Verifica la partita.";
        if(g.Players<=0||g.Hours<=0||string.IsNullOrWhiteSpace(g.Name))warning="Dati partita incompleti.";
        if(g.Members>g.Players)warning="Più tesseramenti che partecipanti. Verifica.";
        if(money && g.Amount>0&&!g.Paid&&g.Method is not ("Bonifico Bancario" or "Satispay"))
            warning="Metodo da verificare in Partite.";
        var seq=history.Values.Select(h=>h.Seq).DefaultIfEmpty().Max();
        if(plan.Ended&&Media&&!g.Deleted&&photos==null)
            warning=(warning+" Disponibilità foto da verificare.").Trim();
        var last=plan.Previous;
        string[] lastKinds=last==null?[]:last.Operation==null?[last.Kind]:history.Values
            .Where(x=>x.Operation==last.Operation&&x.State=="sent").OrderBy(x=>x.Seq).Select(x=>x.Kind).ToArray();
        return new(g,plan,$"{g.Stamp}:{g.Members}:{seq}:{AlbumStamp(g.Album)}",warning,lastKinds,WaRules.ReviewRequested(history));
    }
    static string When(DateTimeOffset? t)=>t.HasValue?WaRules.Local(t.Value).ToString("dd/MM/yyyy HH:mm"):"";
    static string Input(DateTimeOffset t)=>WaRules.Local(t).ToString("yyyy-MM-dd'T'HH:mm");
    object Event(WaEvent e)=>new{e.Operation,included=e.Included?.Where(Allowed).ToArray(),
        reviewIncluded=e.Kind=="photos"&&e.State=="sent"&&(e.Included==null||e.Included.Contains("review")),e.Kind,e.State,e.Actor,at=When(e.Recorded),sent=When(e.Sent),due=When(e.Due),
        wake=When(e.Wake),e.Revision,e.Lang,e.Correction,e.Seq};
    // Caparre stores a manual flag, with no evidence of execution or timestamp.
    static string? RefundCheck(WaGame game,string kind)=>game.Refund switch
    {
        null or ""=>null,
        "NO" when kind=="customer"||!game.Paid=>null,
        "NO"=>"Rimborso NO in Caparre, in contrasto con l’annullamento del campo.",
        "SI"=>"Rimborso SÌ in Caparre. Potrebbe essere già gestito.",
        _=>"Valore del rimborso da verificare in Caparre."
    };

    object Public(Card c,IEnumerable<WaItem> items)
    {
        var g=c.G;
        return new {g.Id,g.Name,g.Players,g.Members,g.Deleted,g.Language,g.Legacy,c.Version,c.Warning,
            date=g.Data.ToString("dd/MM/yyyy"),time=g.Time.ToString(@"hh\:mm"),
            amount=money&&g.Amount>0?g.Amount.ToString("0.00")+" €":null,method=money&&g.Amount>0?g.Method:null,
            deposit=money?c.Plan.Deposit:null,paid=money&&g.Paid&&g.Amount>0,c.Plan.Conflict,due=money?When(c.Plan.Due):"",
            refundChecks=money&&g.Deleted
                ?new[]{"customer","club","rainout"}.ToDictionary(k=>k,k=>RefundCheck(g,k)):null,
            c.LastKinds,c.Requested,
            previous=c.Plan.Previous==null?null:Event(c.Plan.Previous),number=WaRules.Number(g.Prefix,g.Phone),c.Plan.Manual,c.Plan.Ended,
            items=items.Select(i=>new{i.Kind,i.State,i.Reason,i.Rank,at=When(i.At),
                last=i.Last==null?null:Event(i.Last)})};
    }

    public sealed record Filter(int? Id=null,string? Day=null,string? Search=null,string? Kind=null,
        string State="open",int Page=0,int Block=0,bool HistoryOnly=false);
    [HttpPost] public async Task<IActionResult> List([FromBody] Filter f)
    {
        var now=DateTimeOffset.UtcNow;
        var today=WaRules.Local(now).Date;
        var day=today;
        var specific=!string.IsNullOrEmpty(f.Day);
        if(specific&&!DateTime.TryParseExact(f.Day,"yyyy-MM-dd",null,System.Globalization.DateTimeStyles.None,out day))
            return BadRequest("Data non valida.");
        var from=DateTime.SpecifyKind(specific?day:today.AddDays(-7),DateTimeKind.Utc);
        var until=DateTime.SpecifyKind(specific?day.AddDays(1):today.AddDays(91),DateTimeKind.Utc);
        var search=(f.Search??"").Trim();
        if(search.Length>80||f.Block is <0 or >1000||f.Page is <0 or >50)return BadRequest();
        var digits=Regex.Replace(search,"[^0-9]","");
        var games=await db.Database.SqlQueryRaw<WaGame>(GamesSql+"""

            WHERE (CASE WHEN {0}>0 THEN p."Id"={0} ELSE p."Data">={1} AND p."Data"<{2} END)
            AND ({3}='' OR strpos(lower(coalesce(p."NomeRiferimento",'')||' '||coalesce(p."Riferimento",'')),lower({3}))>0
                OR ({4}<>'' AND strpos(regexp_replace(concat(p."PrefissoTelefonoRiferimento",p."TelefonoRiferimento"),'[^0-9]','','g'),{4})>0))
            ORDER BY p."Data",p."OraInizio",p."Id" LIMIT 201 OFFSET {5}
            """,f.Id??0,from,until,search,digits,f.Block*200).ToListAsync();
        var more=games.Count>200;
        if(more)games.RemoveAt(200);
        var latest=games.Count==0?[]:await Latest(games.Select(g=>g.Id).ToArray());
        bool Today(WaItem i)=>i.At.HasValue&&WaRules.Local(i.At.Value).Date==today;
        bool Type(WaItem i)=>string.IsNullOrEmpty(f.Kind)||i.Kind==f.Kind;
        bool Match(WaItem i)=>Type(i)&&(f.State switch{
            "all"=>true,"urgent"=>i.State=="open"&&i.Rank<=1,"today"=>i.State=="open"&&Today(i),
            _=>i.State==f.State}) && (i.Reason!="Solo storico"||f.State is "all" or "sent" or "ignored");
        List<WaItem> Visible(Card c)=>c.Plan.Items.Where(Match).OrderBy(i=>i.Rank).ThenBy(i=>i.At).ToList();

        // Rank the two possible outcomes without I/O. Use a stable slot for an
        // unresolved album so a refresh cannot move records across page boundaries.
        var cards=games.Select(g=>Project(g,latest.GetValueOrDefault(g.Id)??[],now)).ToDictionary(c=>c.G.Id);
        var candidates=new Dictionary<int,WaItem>();
        if(!f.HistoryOnly&&Media&&(string.IsNullOrEmpty(f.Kind)||WaRules.Media(f.Kind)))
        {
            foreach(var c in cards.Values.Where(c=>c.G.Album.HasValue&&c.Plan.Ended&&!c.G.Deleted))
            {
                var history=latest.GetValueOrDefault(c.G.Id)??[];
                var possible=new[]{true,false}.SelectMany(hasPhotos=>
                    rules.Build(c.G,history,now,money,Media,hasPhotos).Items)
                    .Where(i=>WaRules.Media(i.Kind)&&i.State=="open"&&i.Reason!="Solo storico"&&Type(i))
                    .OrderBy(i=>i.Rank).FirstOrDefault();
                if(possible!=null)candidates.Add(c.G.Id,possible);
            }
        }
        bool showAll=(f.State=="all"||f.Id>0)&&string.IsNullOrEmpty(f.Kind);
        var groups=cards.Values.Select(c=>{
            var first=Visible(c).FirstOrDefault();
            var candidate=candidates.GetValueOrDefault(c.G.Id);
            if(candidate!=null&&Match(candidate)&&(first==null||candidate.Rank<first.Rank))first=candidate;
            return new {id=c.G.Id,first,at=first?.At??c.Plan.Start};
        }).Where(x=>x.first!=null||showAll).OrderBy(x=>x.first?.Rank??9)
            .ThenBy(x=>x.at).ThenBy(x=>x.id).ToList();
        var page=groups.Skip(f.Page*12).Take(12).ToList();
        var probes=page.Select(x=>cards[x.id]).Where(c=>!f.HistoryOnly&&Media&&c.Plan.Ended&&
            !c.G.Deleted&&c.G.Album.HasValue&&(showAll||
                (candidates.TryGetValue(c.G.Id,out var candidate)&&Match(candidate)))).ToArray();
        // Request-scoped batches only. EF and the mutable projection stay on the caller.
        foreach(var batch in probes.Chunk(3))
        {
            var results=await Task.WhenAll(batch.Select(c=>Available(c.G.Album!.Value)));
            for(int i=0;i<batch.Length;i++)
            {
                if(results[i]==null)continue;
                var g=batch[i].G;
                cards[g.Id]=Project(g,latest.GetValueOrDefault(g.Id)??[],now,results[i]);
                candidates.Remove(g.Id);
            }
        }
        var all=cards.Values.SelectMany(c=>c.Plan.Items).Where(i=>Type(i)&&i.Reason!="Solo storico").ToList();
        var rows=page.Select(x=>cards[x.id]).Select(c=>new {c,items=Visible(c)})
            .Where(x=>x.items.Count>0||showAll||candidates.ContainsKey(x.c.G.Id))
            .OrderBy(x=>x.items.FirstOrDefault()?.Rank??9).ThenBy(x=>x.items.FirstOrDefault()?.At??x.c.Plan.Start)
            .Select(x=>Public(x.c,x.items));
        return Ok(new {open=all.Count(i=>i.State=="open"),urgent=all.Count(i=>i.State=="open"&&i.Rank<=1),
            today=all.Count(i=>i.State=="open"&&Today(i)),later=all.Count(i=>i.State=="later"),more,
            pendingAlbums=candidates.Count,total=groups.Count,tomorrow=today.AddDays(1).ToString("yyyy-MM-dd")+"T09:00",rows});
    }

    [HttpPost] public async Task<IActionResult> History(int id,long before=long.MaxValue)
    {
        if(!await db.Partite.AnyAsync(g=>g.Id==id))return NotFound();
        var kinds=WaRules.Kinds.Where(Allowed).ToArray();
        var rows=await db.Database.SqlQueryRaw<WaEvent>("SELECT "+Fields+
            " FROM wa1_event WHERE game={0} AND seq<{1} AND kind=ANY({2}) ORDER BY seq DESC LIMIT 27",id,before,kinds).ToListAsync();
        // Keep the last operation whole (at most three activities in one transaction).
        var page=rows.Take(25);
        if(rows.Count>25&&rows[24].Operation is Guid final)
            page=page.Concat(rows.Skip(25).TakeWhile(e=>e.Operation==final));
        return Ok(page.Select(Event));
    }

    public sealed record Template(string Kind,string Lang,string Body,int Revision);
    async Task<Template> Read(string kind,string lang)=>await db.Database.SqlQueryRaw<Template>(
        "SELECT kind AS \"Kind\",lang AS \"Lang\",body AS \"Body\",revision AS \"Revision\" FROM wa1_template WHERE kind={0} AND lang={1}",
        kind,lang).SingleOrDefaultAsync()??new(kind,lang,"{originale}",0);

    static bool RequiresOriginal(string kind)=>kind is "request" or "soon" or "late" or "paid" or "bank-transfer"
        or "summary" or "photos" or "review" or "date" or "time" or "players" or "customer" or "club" or "rainout" or "clear";

    [Authorize(Roles="Admin"),HttpPost]
    public async Task<IActionResult> ModelText([FromBody]Template t,bool save=false)
    {
        if(!Allowed(t.Kind)||t.Lang is not ("ITA" or "ENG"))return Forbid();
        if(!save)return Ok(await Read(t.Kind,t.Lang));
        if(t.Body.Length>3000||string.IsNullOrWhiteSpace(t.Body)||
            Regex.IsMatch(Regex.Replace(t.Body,@"\{(originale|nome|data|ora|durata|arrivo|giocatori|formula|caparra|metodo|termine|mancanti|link|indicazioni|firma)\}",""),@"[{}]"))
            return BadRequest("Testo o segnaposto non valido.");
        if(RequiresOriginal(t.Kind) && (t.Body.Split("{originale}").Length!=2 ||
                !t.Body.Split('\n').Any(line=>line.Trim()=="{originale}")))
            return BadRequest("Inserisci {originale} una sola volta su una riga dedicata per conservare i dati ufficiali.");
        var count=t.Revision==0?await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO wa1_template VALUES ({t.Kind},{t.Lang},{t.Body},1) ON CONFLICT DO NOTHING"):
            await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE wa1_template SET body={t.Body},revision=revision+1 WHERE kind={t.Kind} AND lang={t.Lang} AND revision={t.Revision}");
        return count==1?Ok():Conflict(Changed);
    }


    public sealed record Command(int Id,string Version,string Kind,string Op="draft",string Lang="ITA",
        string? Ticket=null,string? Sent=null,string? Wake=null,bool Together=false,
        bool Played=false,bool Abbreviated=false,string[]? Close=null,string[]? Included=null,
        bool CancellationVerified=false,bool RefundVerified=false,bool Useful=false,bool Directions=false);
    sealed record Proof(int Id,string Version,string Actor,string Kind,string Lang,
        DateTimeOffset Sent,DateTimeOffset? Due,Dictionary<string,int> Revisions,bool Money,string? PaymentUrl);
    static readonly string[] Pair=["reminder","members-reminder"];
    static bool ComposeGame(string kind)=>kind is "reminder" or "members-reminder" or "soon" or "paid";

    // Read every compatible template in one trip, even if the operator switches blocks locally.
    async Task<Dictionary<string,Template>> Choices(string primary,string lang,WaRules.Plan plan,
        Dictionary<string,WaEvent> history,WaGame game)
    {
        IEnumerable<string> possible=primary switch {
            "reminder" or "members-reminder" or "soon"=>["reminder","members-reminder","soon"],
            "paid"=>["members-reminder"],
            "photos" when !WaRules.ReviewRequested(history)=>["review"],
            _=>[]
        };
        bool Open(string k)=>Allowed(k)&&plan.Manual.Contains(k)&&
            history.GetValueOrDefault(k)?.State is not ("sent" or "ignored") &&
            (k!="soon"||game.Method is "Satispay" or "Bonifico Bancario");
        var kinds=possible.Where(Open).Prepend(primary).Distinct().ToArray();
        var rows=await db.Database.SqlQueryRaw<Template>("""
            SELECT kind AS "Kind",lang AS "Lang",body AS "Body",revision AS "Revision"
            FROM wa1_template WHERE kind=ANY({0}) AND lang={1}
            """,kinds,lang).ToListAsync();
        return kinds.ToDictionary(k=>k,k=>rows.Find(x=>x.Kind==k)??new Template(k,lang,"{originale}",0));
    }

    [HttpPost] public async Task<IActionResult> Act([FromBody]Command cmd)
    {
        if(!Allowed(cmd.Kind)||cmd.Lang is not ("ITA" or "ENG"))return Forbid();
        var writing=cmd.Op is "sent" or "later" or "ignored" or "open" or "undo";
        if(!writing&&cmd.Op is not ("draft" or "check"))return BadRequest();
        // Never hold the game or album row while waiting for object storage.
        Guid? checkedAlbum=null;
        if(cmd.Kind=="photos"&&cmd.Op is not ("open" or "undo"))
        {
            checkedAlbum=await db.PhotoAlbums.AsNoTracking().Where(a=>a.PartitaId==cmd.Id&&!a.Partita.IsDeleted)
                .Select(a=>(Guid?)a.Token).SingleOrDefaultAsync();
            if(checkedAlbum==null||!cmd.Version.EndsWith(":"+AlbumStamp(checkedAlbum),StringComparison.Ordinal))
                return Conflict(Changed);
            var available=await Available(checkedAlbum.Value);
            if(available!=true)return Conflict(available==null?"Disponibilità foto da verificare.":"Nessuna foto disponibile.");
        }
        await using var tx=writing?await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted):null;
        if(writing)
            await db.Database.ExecuteSqlInterpolatedAsync($@"SELECT 1 FROM ""Partite"" WHERE ""Id""={cmd.Id} FOR UPDATE");
        if(writing&&checkedAlbum!=null)
            await db.Database.ExecuteSqlInterpolatedAsync($@"SELECT 1 FROM ""PhotoAlbums"" WHERE ""PartitaId""={cmd.Id} FOR SHARE");
        var game=(await db.Database.SqlQueryRaw<WaGame>(GamesSql+" WHERE p.\"Id\"={0}",cmd.Id).ToListAsync()).SingleOrDefault();
        if(game==null)return NotFound();
        var history=(await Latest([game.Id])).GetValueOrDefault(game.Id)??[];
        var now=DateTimeOffset.UtcNow;
        if(checkedAlbum!=null&&game.Album!=checkedAlbum)return Conflict(Changed);
        var card=Project(game,history,now,checkedAlbum!=null?true:null);
        if(card.Version!=cmd.Version)return Conflict(Changed);
        var plan=card.Plan;
        if(cmd.Kind is "soon" or "late" && (plan.Conflict||game.Paid||game.Deleted||game.Amount<=0))
            return Conflict("Sollecito sospeso. Verifica il termine comunicato e lo stato della caparra.");
        var last=history.GetValueOrDefault(cmd.Kind);
        var send=cmd.Op is "draft" or "sent" or "check";
        if(cmd.Op is "undo" or "open")
        {
            if(last==null||last.State=="open"||(cmd.Op=="undo"&&last.Correction!=null))return Conflict(Changed);
            if(cmd.Op=="open"&&last.Due!=null)return BadRequest("Per correggere la prima richiesta usa Annulla registrazione.");
        }
        else if(!plan.Manual.Contains(cmd.Kind)||last?.State is "sent" or "ignored")
            return Conflict(Changed);
        var included=cmd.Included??(cmd.Together&&Pair.Contains(cmd.Kind)?Pair:[cmd.Kind]);
        if(included.Length is <1 or >3 || !included.Contains(cmd.Kind)||
            included.Distinct().Count()!=included.Length||included.Any(k=>!Allowed(k)))
            return BadRequest("Contenuto non consentito.");
        Dictionary<string,Template> models=[];
        var sent=string.IsNullOrEmpty(cmd.Sent)?now.AddTicks(-(now.Ticks%TimeSpan.TicksPerMinute)):WaRules.Parse(cmd.Sent);
        DateTimeOffset? due=plan.Due;
        Proof? proof=null;
        if(send)
        {
            if(cmd.Kind=="request"&&cmd.Op=="draft"&&cmd.Sent=="")
                return BadRequest("Indica l’ora di invio della richiesta.");
            if(cmd.Kind is "review" or "photos"&&!cmd.Played)return BadRequest("Conferma prima lo svolgimento della partita.");
            if(cmd.Kind!="chat"&&(plan.Start==null||game.Hours<=0||game.Players<=0))
                return BadRequest("Verifica data, durata e partecipanti in Partite.");
            if(cmd.Kind is "request" or "soon" or "late"&&game.Method is not ("Bonifico Bancario" or "Satispay"))
                return BadRequest("Seleziona prima il metodo in Partite.");
            if(cmd.Kind is "soon" or "late"&&due==null)return BadRequest("Manca il termine comunicato.");
            if(cmd.Kind is "request" or "paid" or "soon" or "late" or "bank-transfer"&&game.Amount<=0)
                return BadRequest("Manca l’importo della caparra.");
            var neutral=false;
            if(cmd.Kind is "customer" or "club" or "rainout")
            {
                if(!game.Deleted||!cmd.CancellationVerified)
                    return BadRequest("Verifica annullamento, causale e stato della caparra.");
                neutral=RefundCheck(game,cmd.Kind)!=null;
                if(neutral&&!cmd.RefundVerified)return BadRequest("Verifica il rimborso registrato in Caparre.");
                if(game.Amount<0||(game.Paid&&game.Amount==0))
                    return BadRequest("Importo incoerente. Verificalo in Partite prima di procedere.");
            }
            // Keep deferred choices available for an explicit early contact only.
            DateTimeOffset? DeferredUntil(string kind)=>
                history.GetValueOrDefault(kind) is {State:"later",Wake:var wakeAt} && wakeAt>now ? wakeAt:null;
            if(cmd.Together&&cmd.Included==null&&included.Any(k=>k!=cmd.Kind&&DeferredUntil(k)!=null))
                return Conflict("Attività rinviata. Selezionala esplicitamente per anticiparla.");
            models=await Choices(cmd.Kind,cmd.Lang,plan,history,game);
            var model=models[cmd.Kind];
            if(RequiresOriginal(cmd.Kind)&&model.Body.Split("{originale}").Length!=2)
                return BadRequest("Blocco ufficiale mancante o ripetuto. Ripristina il modello.");
            if(included.Any(k=>!models.ContainsKey(k)))return Conflict(Changed);
            if((included.Length>1||cmd.Useful||cmd.Directions)&&
                (included.Any(k=>models[k].Body.Trim()!="{originale}")||
                 ((cmd.Useful||cmd.Directions)&&!ComposeGame(cmd.Kind))))
                return BadRequest("Modello disponibile solo singolarmente.");
            var revisions=models.ToDictionary(m=>m.Key,m=>m.Value.Revision);
            string? PaymentUrl(DateTimeOffset? deadline) =>
                money && !game.Deleted && !game.Paid && !plan.Conflict && game.Method=="Satispay"
                && (cmd.Kind=="request" || models.ContainsKey("soon")) && deadline>now
                    ? WaLinks.Satispay(config["WA1:SatispayShopId"],game.Amount,WaLinks.Demo(Request))
                    : null;
            if(cmd.Op=="draft")
            {
                if(cmd.Kind=="request")
                {
                    if(sent==null||sent>now||sent>=plan.Start)return BadRequest("Orario di invio non attendibile, futuro o ambiguo.");
                    due=WaRules.Deadline(sent.Value,plan.Start!.Value);
                }
                else sent=now;
                var paymentUrl=PaymentUrl(due);
                var ticket=tickets.Protect(JsonSerializer.Serialize(new Proof(game.Id,card.Version,Actor,cmd.Kind,
                    cmd.Lang,sent!.Value,due,revisions,money,paymentUrl)));
                var date=game.Data;
                return Ok(new {ticket,model,paymentUrl,choices=models.Values.Select(m=>new{m.Kind,deferredUntil=When(DeferredUntil(m.Kind)),plain=m.Body.Trim()=="{originale}"}),
                    when=Input(sent.Value),deadline=money?When(due):"",
                    abbreviated=cmd.Kind=="request"&&due<sent.Value.AddHours(36),expired=due<=now,
                    data=new {referente=game.Name,date=date.ToString("dd/MM/yyyy"),time=game.Time.ToString(@"hh\:mm"),
                        duration=WaRules.Duration(game.Hours,cmd.Lang=="ENG"),participants=game.Players,type=game.Formula,
                        registered=game.Members,language=cmd.Lang,privateList=true,
                        address=WaLinks.Field,neutral,paid=money&&game.Amount>0&&game.Paid,
                        paymentMethod=money&&game.Amount>0?game.Method:null,caparra=money?game.Amount.ToString("0.00",System.Globalization.CultureInfo.GetCultureInfo("it-IT"))+" €":null,
                        caparraEn=money?game.Amount.ToString("0.00",System.Globalization.CultureInfo.InvariantCulture)+" EUR":null,
                        depositDate=date.ToString("dd MMMM",System.Globalization.CultureInfo.GetCultureInfo("it-IT")),
                        depositDateEn=date.ToString("dd MMMM",System.Globalization.CultureInfo.GetCultureInfo("en-GB")),
                        reviewUrl=WaRules.Media(cmd.Kind)?WaLinks.Review(Request):null,
                        albumUrl=checkedAlbum.HasValue?WaLinks.Album(Request,checkedAlbum.Value):null,
                        tesseramentoUrl=plan.Start>now&&!game.Deleted?WaLinks.Membership(Request,game.Id):null}});
            }
            try { proof=JsonSerializer.Deserialize<Proof>(tickets.Unprotect(cmd.Ticket??"")); }
            catch(System.Security.Cryptography.CryptographicException){return Conflict(Changed);}
            if(proof==null||proof.Actor!=Actor||proof.Version!=card.Version||proof.Id!=game.Id||
               proof.Kind!=cmd.Kind||proof.Lang!=cmd.Lang||proof.Money!=money||
               included.Any(k=>!proof.Revisions.TryGetValue(k,out int rev)||rev!=revisions[k]))return Conflict(Changed);
            if(cmd.Kind=="request")
            {
                sent=proof.Sent;due=proof.Due;
                if(due<sent.Value.AddHours(36)&&!cmd.Abbreviated)return BadRequest("Conferma il termine abbreviato.");
                if(cmd.Op=="check"&&due<=now)return Conflict("Termine superato. Puoi registrare solo un invio già avvenuto.");
            }
            else sent=now;
            // The original deposit request can still be recorded retrospectively.
            if((cmd.Kind=="request" || included.Contains("soon")) && due>now &&
                proof.PaymentUrl!=PaymentUrl(due))return Conflict(Changed);
            if(cmd.Op=="check")return Ok();
        }
        if(cmd.Op=="later"&&cmd.Kind=="soon"&&WaRules.Parse(cmd.Wake)>=plan.Due)
            return BadRequest("Scegli un orario prima della scadenza. La scadenza non cambia.");
        var wake=WaRules.Parse(cmd.Wake);
        if(cmd.Op=="later"&&(wake==null||wake<=now||(!plan.Ended&&wake>=plan.Start)))
            return BadRequest("Scegli un orario futuro valido, prima della partita se deve ancora iniziare.");
        string[] close=cmd.Op=="sent"?cmd.Close??(included.Length==1?[cmd.Kind]:[]):[cmd.Kind];
        if(close.Length==0||close.Length>included.Length||close.Distinct().Count()!=close.Length||
            close.Any(k=>!included.Contains(k)))return BadRequest("Conferma solo attività incluse nel messaggio.");
        Guid? operation=cmd.Op=="sent"?Guid.NewGuid():null;
        string[]? contents=operation!=null?included:null;
        foreach(var k in close)
        {
            var state=cmd.Op=="undo"?"open":cmd.Op;
            long? correction=cmd.Op=="undo"?last!.Seq:null;
            DateTimeOffset? sentAt=state=="sent"?sent:null;
            DateTimeOffset? deadline=k=="request"&&state=="sent"?due:null;
            DateTimeOffset? resume=state=="later"?wake:null;
            int? revision=proof==null?null:models[k].Revision;
            string? lang=proof?.Lang;
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO wa1_event(game,kind,state,actor,sent,due,wake,lang,revision,correction,operation_id,included)
                VALUES ({game.Id},{k},{state},{Actor},{sentAt},{deadline},{resume},{lang},{revision},{correction},{operation},{contents})
                """);
        }
        await tx!.CommitAsync();
        return Ok();
    }
}
