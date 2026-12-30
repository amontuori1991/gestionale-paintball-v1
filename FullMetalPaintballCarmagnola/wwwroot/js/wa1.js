(() => {
'use strict';
const $=s=>document.querySelector(s), esc=v=>String(v??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const form=$('#filters'), panel=$('#panel'), detail=$('#details'), shared=window.bookingMessages;
const money=document.body.dataset.money==='True',demo=document.body.dataset.demo==='True';
function decide(title,reason,yes,keep='Mantieni bozza'){
  const dialog=$('#decision');
  $('#decisionHeading').textContent=title;$('#reason').textContent=reason;
  $('#accept').textContent=yes;$('#keep').textContent=keep;dialog.returnValue='cancel';
  return new Promise(resolve=>{
    dialog.onsubmit=dialog.oncancel=e=>{
      e.preventDefault();
      dialog.close();
      resolve(e.submitter?.value==='ok');
    };
    dialog.showModal();
  });
}
const correctionText='Annulla registrazione corregge un esito inserito per errore. Riapri attività permette di ricontattare il cliente dopo un invio effettivo. La cronologia resta disponibile.';
const names={request:'Richiesta caparra',soon:'Sollecito caparra',late:'Caparra scaduta',paid:'Ricezione caparra',
  chat:'Chat libera','bank-transfer':'Dati bonifico',summary:'Riepilogo completo',link:'Link tesseramento',
  photos:'Foto partita',review:'Recensione','members-reminder':'Sollecito tesseramenti',reminder:'Promemoria partita',
  short:'Riepilogo rapido',weather:'Meteo in valutazione',clear:'Condizioni favorevoli',rainout:'Annullamento per maltempo',date:'Variazione data',time:'Variazione orario',
  players:'Variazione giocatori',customer:'Disdetta del cliente',club:'Annullamento del campo'};
const states={open:'Da fare',later:'Rinviata',ignored:'Ignorata',sent:'Inviato confermato dall’operatore'};
const types=Object.keys(names).filter(k=>(document.body.dataset.money==='True'||!['request','soon','late','paid','bank-transfer','customer','club','rainout','short','summary'].includes(k))
 &&(document.body.dataset.media==='True'||!['photos','review'].includes(k)));
const options=list=>list.map(k=>`<option value="${k}">${names[k]}</option>`).join('');
form.elements.kind.innerHTML='<option value="">Tutti i tipi</option>'+options(types);
const selected=new Set();
let id=Number(document.body.dataset.game)||null, page=0, block=0, rows=[], tomorrow='', busy=false, generation=0, rain=false;
if(id)form.elements.state.value='all';
const token=$('[name=__RequestVerificationToken]').value;
async function api(action,body){
  const res=await fetch('/Comunicazioni/'+action,{method:'POST',headers:{'Content-Type':'application/json',RequestVerificationToken:token},
    body:JSON.stringify(body),cache:'no-store',redirect:'error'});
  const text=await res.text();
  if(!res.ok)throw Error([400,409,503].includes(res.status)&&text&&!text.startsWith('{')?text:'Operazione non disponibile. Verifica accesso e aggiorna la pagina.');
  return text?JSON.parse(text):null;
}
function notice(s,success=false){
  const area=$(panel.open?'#error':'#feedback');area.classList.toggle('success',success);area.textContent=s;
  if(s)area.scrollIntoView({block:'nearest'});
}
async function run(fn){
  if(busy)return;
  busy=true;notice('');
  try{await fn()}catch(err){notice(err.message||'Riprova dopo aver verificato la rete.')}
  finally{busy=false}
}
function show(title,html){
  detail.onclick=detail.onchange=detail.oninput=null;
  $('#heading').textContent=title;detail.innerHTML=html;$('#error').textContent='';
  if(!panel.open)panel.showModal();
  panel.scrollTop=0;
}
$('#exit').onclick=()=>panel.close();
panel.onclose=()=>{detail.replaceChildren();generation++};
const tag=(label,hot=false)=>`<span class="pill ${hot?'hot':''}">${esc(label)}</span>`;
const btn=(action,title,kind='',primary=false)=>`<button data-action="${action}" data-kind="${kind}" class="${primary?'primary':''}">${title}</button>`;
function summary(g){
  return `<div class="bar"><h2>${esc(g.name||'Referente mancante')}</h2>${tag(g.language)}</div>
  <div class="meta"><b>${g.date} · ${g.time}</b><span>${g.players} giocatori</span><span>${g.members}/${g.players} tesserati</span></div>
  <div class="meta">${g.deleted?'<span class="pill cancelled">Prenotazione annullata</span>':''}
    ${g.deposit?tag(g.paid?'Versamento confermato':g.deposit,['Scaduta','In scadenza','Richiesta da verificare','Da verificare','Termine da verificare'].includes(g.deposit)):''}
    ${g.amount?esc((g.paid?'Versato ':g.deleted?'Da verificare ':'Importo previsto ')+g.amount+(g.method?' · '+g.method:'')):''}</div>
  ${g.due?`<p>Termine comunicato · <b>${g.due}</b></p>`:''}
  ${g.previous?'<p>Ultimo invio · '+g.lastKinds.map(k=>names[k]).join(' + ')+' · '+g.previous.sent+'</p>':''}
  ${g.conflict?`<p class="warn">Nuovo inizio · ${g.date} ${g.time}. È precedente al termine comunicato. Verifica la richiesta nello storico. I solleciti restano sospesi.</p>`:''}
  ${g.warning?`<p class="warn">${esc(g.warning)}</p>`:''}
  ${!g.number?'<p class="warn">Numero non valido · puoi copiare il testo.</p>':''}`;
}
function row(g){
  const work=g.items.map(i=>{
    if(i.kind==='verify')return `<div class="line"><strong>Verifica scadenza</strong>${btn('history','Verifica nello storico','',true)}</div>`;
    const current=i.state==='open'&&i.reason!=='Solo storico';
    return `<div class="line"><div>${tag(current?['Scaduta','Urgente'][i.rank]||'Da fare':states[i.state],current&&i.rank<2)}
      <h3>${names[i.kind]}</h3><p>${esc(i.reason)}</p>
      ${i.last?`<p>${states[i.last.state]} · ${i.last.wake||i.last.at}</p>`:g.previous?'':'<p>Nessun esito registrato</p>'}</div>
      ${current?btn('write','Scrivi',i.kind,true):''}${btn('more','Opzioni',i.kind)}</div>`;
  }).join('');
  return `<article data-game="${g.id}"><div>${summary(g)}
    <div class="tools">${btn('manual','Altri testi')+btn('history','Storico')}<a href="/Partite/Edit/${g.id}">Apri partita ↗</a></div>
    ${rain&&weatherKinds.some(k=>g.manual.includes(k))?'<label><input type="checkbox" class="pick" '+(picked(g)?'checked':'')+'> Includi per maltempo</label><div class="rain" '+(picked(g)?'':'hidden')+'>'+btn('weather','Prepara maltempo','',true)+'</div>':'' }</div>
    <div>${work||'<p>Nessuna azione proposta. Usa Altri testi per una bozza manuale.</p>'}</div></article>`;
}
async function list(){
  const f=Object.fromEntries(new FormData(form));
  const result=await api('List',{...f,id,page,block});
  rows=result.rows;tomorrow=result.tomorrow;
  $('#counts').innerHTML=Object.entries({open:'Da fare',urgent:'Urgenti',today:'Oggi',later:'Rinviate'}).map(([k,v])=>
    `<button aria-pressed="${f.state===k}" data-state="${k}">${v}<b>${result[k]}</b></button>`).join('');
  $('#scope').textContent=`${result.total} partite · ${id?'Singola partita':f.day?'Giornata selezionata':'Ultimi 7 e prossimi 90 giorni'}${result.more||block?' · Conteggi nel blocco '+(block+1)+' (200 partite)':''}`;
  if(result.pendingAlbums)$('#scope').textContent+=' · Album da verificare: '+result.pendingAlbums+' (azioni non conteggiate)';
  if(result.total!==result.rows.length&&['photos','review'].includes(f.kind))
    $('#scope').textContent='Pagina '+(page+1)+' · '+result.rows.length+' risultati visibili · '+result.pendingAlbums+' album da verificare';
  $('#rain').hidden=!f.day||!!id;$('#selectDay').hidden=!rain;
  $('#rows').innerHTML=rows.map(row).join('')||'<div class="empty"><h2>Nessuna attività in questa vista</h2><p>Prova Tutte le partite o scegli una data per consultare lo storico.</p></div>';
  $('#pages').innerHTML=(block?btn('prevB','Blocco precedente'):'')+(page?btn('prev','Indietro'):'')+
    (result.total>12?`<span>${page+1} / ${Math.ceil(result.total/12)}</span>`:'')+((page+1)*12<result.total?btn('next','Avanti'):'')+
    (result.more?btn('nextB','Blocco successivo'):'');
}
function reload(){page=block=0;run(list)}
form.onsubmit=e=>{e.preventDefault();id=null;rain=false;reload()};
$('#refresh').onclick=()=>run(list);
$('#reset').onclick=()=>{form.reset();id=null;rain=false;reload()};
$('#counts').onclick=e=>{const b=e.target.closest('button');if(b){form.elements.state.value=b.dataset.state;reload()}};
$('#rain').onclick=()=>{
  if(!form.elements.day.value)return notice('Seleziona la data della partita.');
  selected.clear();$('#pickAll').checked=false;rain=true;form.elements.search.value='';
  form.elements.kind.value='';form.elements.state.value='all';reload();
};
form.elements.day.oninput=form.elements.day.onchange=()=>{rain=false;$('#selectDay').hidden=true;$('#rain').hidden=!form.elements.day.value||!!id;$('#rows').replaceChildren()};
$('#pages').onclick=e=>{const a=e.target.dataset.action;if(!a)return;
  if(a.endsWith('B')){block+=a=='nextB'?1:-1;page=0}else page+=a=='next'?1:-1;
  run(list);window.scrollTo(0,0)};
function eventLine(e){
  return `<div class="timeline"><b>${names[e.kind]} · ${e.correction?'Registrazione annullata #'+e.correction:states[e.state]}</b>
    <p>${e.at} · Operatore ${esc(e.actor)} · #${e.seq}</p>
    ${e.sent?`Invio indicato ${e.sent} · ${e.lang} · rev. ${e.revision}`:''}
    ${e.reviewIncluded?'<p>Richiesta di recensione inclusa nelle foto · pubblicazione non verificata</p>':''}
    ${e.due?' · Termine '+e.due:''}${e.wake?' · Riprendi '+e.wake:''}</div>`;
}
const command=(g,kind,op)=>({id:g.id,version:g.version,kind,op,lang:g.language==='ENG'?'ENG':'ITA'});
async function record(cmd){
  await api('Act',cmd);
  panel.close();
  const top=window.scrollY;
  await list();window.scrollTo(0,top);
  $('#feedback').classList.add('success');$('#feedback').textContent=cmd.op==='sent'?states.sent:'Esito registrato.';
  const b=document.createElement('button');b.textContent='Storico e correzioni';
  b.onclick=()=>run(()=>historyFor(cmd.id));$('#feedback').append(' ',b);
}
async function historyFor(game,before=''){
  const log=await api('History?id='+game+(before?'&before='+before:''),{});
  const fresh=(await api('List',{id:game,state:'all',historyOnly:true})).rows[0];
  const grouped=new Map();
  for(const entry of log){
    const key=entry.operation||entry.seq;
    if(!grouped.has(key))grouped.set(key,[]);
    grouped.get(key).push(entry);
  }
  show('Storico',summary(fresh)+'<p>'+correctionText+'</p>'+(log.length?'':'<p>Nessun esito registrato.</p>')+
    [...grouped.values()].map(group=>'<section class="operation">'+
    (group.length>1?'<strong>Invio unico · '+group.map(e=>names[e.kind]).join(' + ')+'</strong>':'')+
    group.map(e=>eventLine(e)+(fresh.items.some(i=>i.last?.seq===e.seq)&&e.state!=='open'?
      btn('undo','Annulla registrazione',e.kind)+(e.due?'':btn('open','Riapri attività',e.kind)):'')).join('')+'</section>').join('')+
    (log.length>=25?btn('older','Precedenti'):''));
  detail.onclick=e=>{
    const {action,kind}=e.target.dataset;
    if(action==='older')run(()=>historyFor(game,log.at(-1).seq));
    else if(action)run(async()=>{
      if(await decide(names[kind],correctionText,action==='undo'?'Annulla registrazione':'Riapri attività','Indietro'))
        await record(command(fresh,kind,action));
    });
  };
}
function more(g,k){
  const item=g.items.find(i=>i.kind===k);
  show(names[k],summary(g)+(item?.last?eventLine(item.last):'')+
    (k==='request'?'<p>La prima richiesta confermata fissa il termine. Se hai già scritto, indica l’ora effettiva nella bozza.</p>':'')+
    (k==='late'?'<p class="warn">Decidi se contattare il referente. Nessuna modifica alla prenotazione.</p>':'')+
    `<div class="tools">${!['sent','ignored'].includes(item?.state)&&g.manual.includes(k)?
      btn('write','Scrivi',k,true)+btn('tomorrow','Rimanda a domani')+btn('ignored','Ignora'):''}
      ${item?.last&&item.state!=='open'?btn('undo','Annulla registrazione')+(item.last.due?'':btn('open','Riapri attività')):''}
      ${btn('history','Storico')}</div>`+
    (g.manual.includes(k)&&!['sent','ignored'].includes(item?.state)?
      `<label>Scegli data e ora · Roma<input id="wake" type="datetime-local" value="${tomorrow}"></label>
       <p>Il rinvio non modifica la scadenza della caparra.</p>${btn('later','Rinvia') }`:''));
  detail.onclick=e=>run(async()=>{
    const a=e.target.dataset.action;
    if(a==='write')return compose(g,k);
    if(a==='history')return historyFor(g.id);
    if(!a)return;
    if(['undo','open'].includes(a)&&!await decide(names[k],correctionText,a==='undo'?'Annulla registrazione':'Riapri attività','Indietro'))return;
    await record({...command(g,k,a==='tomorrow'?'later':a),wake:a==='tomorrow'?tomorrow:$('#wake')?.value});
  });
}
function manual(g,weatherOnly=false){
  const sections={'Comunicazioni generali':['chat','summary','short'],'Pagamenti':['request','bank-transfer','soon','late','paid'],
    'Preparazione partita':['link','members-reminder','reminder'],'Variazioni':['date','time','players'],
    'Comunicazioni straordinarie':['weather','clear','rainout','customer','club'],'Post-partita':['photos','review']};
  show(weatherOnly?'Maltempo':'Altri testi',summary(g)+'<p>Una partita, una chat. Per ripetere un’azione già chiusa, riaprila dallo storico.</p>'+
    Object.entries(sections).map(([title,keys])=>{
      const choices=keys.filter(k=>g.manual.includes(k)&&(!weatherOnly||weatherKinds.includes(k)));
      return choices.length?`<h3>${title}</h3><div class="split">${choices.map(k=>btn('write',names[k],k)).join('')}</div>`:'';
    }).join(''));
  detail.onclick=e=>{const k=e.target.dataset.kind;if(k)run(()=>compose(g,k))};
}
const weatherKinds=['weather','clear','rainout'];
function picked(g){return $('#pickAll').checked?!selected.has(g.id):selected.has(g.id)}
$('#pickAll').onchange=()=>{selected.clear();$('#rows').innerHTML=rows.map(row).join('')};
$('#rows').onchange=e=>{
  if(!e.target.matches('.pick'))return;
  const article=e.target.closest('article'),key=Number(article.dataset.game);
  if(e.target.checked!==$('#pickAll').checked)selected.add(key);else selected.delete(key);
  article.querySelector('.rain').hidden=!e.target.checked;
};
$('#rows').onclick=e=>{
  const b=e.target.closest('button');if(!b)return;
  const g=rows.find(x=>x.id===Number(b.closest('article').dataset.game));
  const {action,kind}=b.dataset;
  run(()=>({manual,weather:g=>manual(g,true),write:compose,history:g=>historyFor(g.id),more}[action])(g,kind));
};


const protectedKinds=new Set(['request','soon','late','paid','bank-transfer','summary','photos','review','date','time','players','customer','club','rainout','clear']);
function message(k,d,deadline,original='',previous='',pay='',blocks=[k],extras={},capture={}){
  const en=d.language==='ENG', pick=(it,eng)=>en?eng:it;
  const amount=en?d.caparraEn:d.caparra, slot=d.date+' · '+d.time;
  if(k==='chat'||k==='summary')return original;
  if(['request','paid','late','soon','bank-transfer'].includes(k)&&!amount)throw Error('Manca l’importo della caparra.');
  if((k==='request'||blocks.some(x=>['soon','late'].includes(x)))&&!deadline)throw Error('Manca il termine comunicato.');
  const has=x=>blocks.includes(x);
  const post=k==='photos'||k==='review';
  const hello=pick('Ciao','Hi')+(d.referente?' '+d.referente:'')+'!';
  const greeting=post?hello+pick(' Grazie per aver giocato con noi 🎯',' Thanks for playing with us 🎯'):hello;
  const end=pick('A presto sul campo!','See you at the field!');
  const receipt=pick('Grazie!','Thank you!');
  const sections=[greeting];
  const cancel=['customer','club','rainout'].includes(k);
  const bank=()=>shared.buildBankTransferText({dataset:{...d,structured:true}});
  if(k==='paid'){
    if(!d.paid)throw Error('Pagamento da verificare.');
    sections.push(pick(`Abbiamo ricevuto la caparra di *${amount}*. Prenotazione confermata!`,
      `We received your *${amount}* deposit. Booking confirmed!`));
  }
  if(!post){
    sections.push(`📅 *${slot}*`+(cancel?'':`\n${d.participants} ${pick('giocatori','players')} · ${d.duration}`));
  }
  if(k==='short'){
    sections.push(`${d.type}`+(d.paymentMethod?'\n'+pick('Caparra: ','Deposit: ')+amount:''));
  }
  if(has('reminder'))sections.push(pick('Vi aspettiamo al campo 15–20 minuti prima dell’orario di gioco.',
    'Please arrive at the field 15–20 minutes before your game.'));
  if(has('members-reminder')||k==='link'||k==='short'){
    if(!d.tesseramentoUrl)throw Error('Manca il link tesseramento.');
    const n=d.participants-d.registered;
    if(has('members-reminder')&&n<=0)throw Error('Non mancano tesseramenti.');
    const missing=has('members-reminder')?pick(
      `*Tesseramenti* · ${d.registered} su ${d.participants} ricevuti. ${n===1?'Ne manca 1':'Ne mancano '+n}. Puoi inoltrare il modulo a chi deve ancora compilarlo?`,
      `*Membership forms* · ${d.registered} of ${d.participants} received. ${n} still missing. Please share the form with those who still need to complete it.`):
      pick('Modulo di tesseramento per i partecipanti','Membership form for your group');
    sections.push(missing+'\n'+d.tesseramentoUrl);
  }
  if(has('soon'))sections.push(pick(
    `Ti ricordiamo che la caparra di *${amount}* è da versare entro il *${deadline}* (ora italiana). Se hai già pagato, ce lo fai sapere?`,
    `A friendly reminder that your *${amount}* deposit is due by *${deadline}* (Italian time). Please let us know if you have already paid.`));
  if(k==='late')sections.push(pick(
    `Il termine per la caparra di *${amount}* era il ${deadline} (ora italiana). Hai già effettuato il pagamento? Siete ancora interessati a giocare?`,
    `The *${amount}* deposit was due on ${deadline} (Italian time). Have you already paid? Is your group still interested in playing?`));
  if(k==='request'){
    const transfer=shared.isBankTransfer({dataset:d});
    sections.push(pick(`Ti chiediamo una caparra${transfer?' tramite bonifico':' di *'+amount+'*'} entro il *${deadline}* (ora italiana).`,
      `Please pay a deposit${transfer?' by bank transfer':' of *'+amount+'*'} by *${deadline}* (Italian time).`));
    if(transfer)sections.push(bank());
  }
  if((k==='request'||has('soon'))&&d.paymentMethod==='Satispay'&&!d.paid){
    if(pay)sections.push(pick(
      '📲 *Pagamento tramite Satispay*\n\nPuoi versare la caparra da questo link:\n',
      '📲 *Pay with Satispay*\n\nYou can pay the deposit using this link:\n')+pay+
      pick('\n\nDopo il pagamento, avvisaci qui in chat.','\n\nOnce you’ve paid, please let us know here in the chat.'));
    else sections.push(pick('Ti invieremo una richiesta Satispay a distanza separata.',
      'We’ll send you a separate Satispay payment request.'));
  }
  if(k==='bank-transfer')sections.push(bank());
  if(k==='weather')sections.push(pick('Stiamo valutando le condizioni meteo. Aspettate un nostro aggiornamento prima di partire per il campo.',
    'We’re assessing the weather. Please wait for our update before leaving for the field.'));
  if(k==='clear'&&!d.paid)sections.push(pick('Le condizioni meteo sono favorevoli.','The weather looks good.'));
  if(k==='clear'&&d.paid)sections.push(pick('Le condizioni meteo sono favorevoli. La partita è confermata!',
    'The weather looks good. Your game is confirmed!'));
  if(cancel){
    sections.push(k==='customer'?pick('Abbiamo ricevuto la vostra disdetta.','We have received your cancellation.'):
      k==='rainout'?pick('Ci dispiace, abbiamo annullato la partita per maltempo.','We are sorry we had to cancel your game due to bad weather.'):
      pick('Ci dispiace, abbiamo dovuto annullare la partita.','We are sorry we had to cancel your game.'));
    if(d.paid&&d.neutral)sections.push(pick(
      'Per chiarimenti sulla caparra puoi scriverci qui.',
      'If you have questions about the deposit, please contact us here.'));
    else if(d.paid)sections.push(k==='customer'?pick(`In caso di disdetta del cliente la caparra versata di ${amount} non è rimborsabile.`,
      `When guests cancel, the ${amount} deposit is non-refundable.`):
      pick(`Provvederemo al rimborso della caparra versata di *${amount}*.`,`We will refund your *${amount}* deposit.`));
  }
  if(['date','time','players'].includes(k)){
    if(!previous)throw Error('Indica il valore precedente verificato.');
    const label={date:pick('Data','Date'),time:pick('Orario','Time'),players:pick('Giocatori','Players')}[k];
    sections.push(`${label}: ${previous} → ${k==='players'?d.participants:d[k]}`);
  }
  if(extras.useful)sections.push(pick('Campo all’aperto, spogliatoio disponibile, senza docce.','Outdoor field with a changing room and no showers.')+
    (money?pick(' Saldo in contanti o con Satispay.',' Pay the balance in cash or with Satispay.'):''));
  if(extras.directions)sections.push(`📍 ${d.address}\n${demo?'https://demo.invalid/mappa':'https://www.google.com/maps/search/?api=1&query='+encodeURIComponent(d.address)}`);
  if(k==='photos'){
    if(!d.albumUrl)throw Error('Album non disponibile.');
    sections.push(pick('📸 *Le foto della vostra partita*','📸 *Your game photos*')+'\n'+d.albumUrl,
      pick('Ogni foto resta disponibile per 7 giorni dal caricamento. Controlla la scadenza indicata sotto ciascuna foto e scaricala in tempo. Condividi il link solo con il tuo gruppo.',
      'Photos are available for 7 days after upload. Check the expiry below each photo and download it in time. Share the link only with your group.'));
  }
  if(has('review')){
    if(!d.reviewUrl)throw Error('Link recensione mancante.');
    sections.push(pick('⭐ Se ti va, raccontaci la tua esperienza su Google','⭐ If you like, tell us about your experience on Google')+'\n'+d.reviewUrl);
  }
  capture.core=sections.slice(1).join('\n\n');
  sections.push((cancel||k==='clear'&&!d.paid||['weather','late','request','bank-transfer'].includes(k)?receipt:end)+'\n*Full Metal Paintball Carmagnola*');
  return sections.join('\n\n');
}
function render(model,d,deadline,original){
  const en=d.language==='ENG';
  const vars={originale:original,nome:d.referente,data:d.date,ora:d.time,durata:d.duration,
    arrivo:en?'15–20 minutes early':'15–20 minuti prima',giocatori:d.participants,formula:d.type,
    caparra:en?d.caparraEn:d.caparra,metodo:d.paymentMethod,termine:deadline,
    mancanti:Math.max(0,d.participants-d.registered),link:d.tesseramentoUrl,
    indicazioni:en?'Outdoor field, changing room, no showers.':'Campo all’aperto, spogliatoio senza docce.',
    firma:'Full Metal Paintball Carmagnola'};
  if(protectedKinds.has(model.kind)&&(!original.trim()||!model.body.includes('{originale}')))
    throw Error('Manca il blocco ufficiale. Controlla il modello e i dati della partita.');
  return model.body.split('\n').map(line=>{
    let omit=false;
    const value=line.replace(/\{(\w+)\}/g,(_,k)=>{
      if(vars[k]==null||vars[k]==='')omit=true;
      return vars[k]??'';
    });
    // Legacy templates may put optional fields next to the official block.
    return omit&&!line.includes('{originale}')?'':value.trimEnd();
  }).join('\n').trim();
}
async function source(k,id,lang){
  const route={photos:'Foto/Messaggio',review:'Foto/Recensione',summary:'Partite/GeneraMessaggioPrenotazione'}[k];
  if(!route)return '';
  const r=await fetch(`/${route}/${id}?anteprima=true&lingua=${lang}`,{cache:'no-store',redirect:'error'});
  if(!r.ok)throw Error('Testo ufficiale o album non disponibile.');
  const result=await r.json();
  if(!result.message&&!result.messaggioWhatsapp)throw Error('Verifica formula e listino in Partite.');
  return result.message||result.messaggioWhatsapp;
}
async function copy(text){
  try{await navigator.clipboard.writeText(text);notice('Copiato. Controlla l’account Business.',true)}
  catch{const temp=document.createElement('textarea');temp.value=text;detail.append(temp);temp.focus();temp.select();
    if(document.execCommand('copy')){temp.remove();notice('Copiato.',true)}else notice('Seleziona e copia il testo nel campo in fondo.')}
}
async function compose(g,k){
  if(g.items.some(i=>i.kind===k&&['sent','ignored'].includes(i.state)))return more(g,k);
  const review=['review','photos'].includes(k),change=['date','time','players'].includes(k);
  const cancel=['customer','club','rainout'].includes(k);
  const refundCheck=cancel&&g.refundChecks?.[k];
  const game=['reminder','members-reminder','soon','paid'].includes(k);
  const cmd=command(g,k,'draft');
  show(names[k],summary(g)+`<p><b>${g.number?'+'+g.number:'Numero da correggere'}</b> · Controlla il destinatario e scegli l’account Business.</p>
    ${demo?'<p class="demo">Link di prova · navigazione esterna bloccata</p>':''}
    <div class="split"><label>Lingua<select id="lang"><option>ITA</option><option>ENG</option></select></label>
    ${k==='request'?'<label>Invio · Roma<input id="sent" type="datetime-local"></label>':''}</div>
    ${k==='request'?'<p>Richiesta già partita? Usa l’ora reale e verifica il termine prima di registrarla.</p>':''}
    ${review?'<label><input id="played" type="checkbox"> Confermo che la partita si è svolta</label>':''}
    ${cancel?`<label class="warn"><input id="cancelOK" type="checkbox"> Ho verificato la causale (${names[k]}), l’annullamento e ${g.paid?'il versamento di '+esc(g.amount):'l’assenza di versamenti'}.</label>`:''}
    ${refundCheck?`<label class="warn"><input id="refundOK" type="checkbox"> ${esc(refundCheck)} Ho verificato la registrazione e la causale. Uso un testo neutro senza dichiarare o promettere rimborsi.</label>`:''}
    ${change?'<label>Valore precedente verificato<input id="old" maxlength="60" autocomplete="off"></label>':''}
    ${k==='request'&&g.legacy?'<p class="warn">Verifica nella chat se esiste già una richiesta. In quel caso usa l’ora originaria e controlla che il termine coincida.</p>':''}
    ${k==='bank-transfer'?'<p>Per fissare il termine usa Richiesta caparra.</p>':''}
    <button id="retry" data-action="retry" hidden>Rigenera bozza</button><div id="preview"></div>`);
  $('#lang').value=cmd.lang;
  const turn=generation, alive=()=>turn===generation&&panel.open;
  const controls=[...detail.querySelectorAll('input,select')];
  const snapshot=()=>controls.map(c=>c.type==='checkbox'?c.checked:c.value);
  const restore=()=>controls.forEach((c,i)=>{
    if(c.type==='checkbox')c.checked=accepted[i];else c.value=accepted[i];
  });
  let draft,edited=false,accepted=snapshot(),valid=false,failed=false,official='',sourceText='',previous='',includeLink=true;
  let chosen=new Set([k]),extras={useful:false,directions:false};
  const active=()=>[...chosen], leaveOpen=new Set();
  const outcomes=()=>active().filter(key=>!leaveOpen.has(key));
  let showOutcomes=false;
  const toggle=(key,title,on)=>`<label><input type="checkbox" data-block="${key}" ${on?'checked':''}>${esc(title)}</label>`;
  function problem(){
    if(!valid)return 'Rigenera la bozza prima di usarla.';
    if(draft.abbreviated&&!$('#short')?.checked)return 'Conferma il termine abbreviato per continuare.';
    const text=$('#body').value.trim();
    if((!text&&k!=='chat')||/[{}]/.test(text))return 'Completa il testo e rimuovi i segnaposto.';
    if(draft.data.paymentMethod==='Satispay'&&(game||k==='request'||k==='late')){
      const expected=includeLink&&(k==='request'||chosen.has('soon'))?draft.paymentUrl:null;
      const urls=text.match(/https?:\/\/(?:www\.satispay\.com|demo\.invalid)\/app\/pay\/shops\/\S*/gi)||[];
      if(expected?urls.length!==1||urls[0]!==expected:urls.length)
        return 'Controlla il link Satispay. Usa solo quello proposto per questa caparra, una volta.';
    }
    if((protectedKinds.has(k)||game&&draft.model.body.includes('{originale}')||chosen.size>1)&&!text.includes(official))
      return 'Mantieni il contenuto selezionato. Puoi personalizzare il saluto e la chiusura.';
    return '';
  }
  function gate(){
    $('#go')?.replaceChildren();
    const error=problem(),empty=outcomes().length===0;
    for(const button of detail.querySelectorAll('[data-action=copy],[data-action=check],[data-action=sent]'))
      button.disabled=!!error||(button.dataset.action==='check'&&!g.number)||
        (button.dataset.action==='sent'&&empty);
    if($('#validation'))$('#validation').textContent=error||(empty?'Seleziona almeno un’attività da chiudere per registrare l’invio.':'');
  }
  function build(result,raw,old,blocks,more,withLink=includeLink){
    const link=withLink?result.paymentUrl:null;
    const capture={};
    const original=message(k,result.data,result.deadline,raw,old,link,blocks,more,capture);
    const text=render(result.model,result.data,result.deadline,original);
    // Boundaries are created by message(), never inferred from an operator's template.
    const fixed=capture.core??original;
    return {text,fixed:fixed.replace(/\r\n?/g,'\n').trim()};
  }
  function fill(built){
    official=built.fixed;edited=false;
    const body=$('#body');body.value=built.text;
    const payment=$('#payment');
    payment.hidden=!(draft.data.paymentMethod==='Satispay'&&!draft.expired&&(k==='request'||chosen.has('soon')));
    payment.innerHTML=payment.hidden?'':draft.paymentUrl?
      `<legend>Satispay · ${esc(g.amount)}</legend>
       ${toggle('payment','Includi il link di pagamento',includeLink)}
       ${includeLink?`<label>Link Satispay a distanza<input id="pay" type="url" readonly value="${esc(draft.paymentUrl)}"></label>
       <small>Il termine comunicato non disattiva il link. Verifica sempre l’incasso manualmente.</small>`:
       '<small>Richiesta separata. Il link è escluso da questa bozza.</small>'}`:
      '<p class="warn">Link non disponibile. Verifica importo e configurazione del punto vendita. Usa una richiesta separata.</p>';
    showOutcomes ||= chosen.size>1;
    $('#outcomes').innerHTML=!showOutcomes?'':`<fieldset><legend>Attività da chiudere</legend>
      ${active().map(key=>`<label><input type="checkbox" name="close" value="${key}" ${leaveOpen.has(key)?'':'checked'}> ${names[key]}</label>`).join('')}</fieldset>`;
    const update=()=>{
      $('#length').textContent=`${body.value.length} caratteri · ${body.value.length>900?'Testo lungo, se troncato usa Copia.':'Modifiche valide solo qui.'}`;
      gate();
    };
    body.oninput=()=>{edited=true;update()};update();
  }
  async function block(input){
    const key=input.dataset.block,on=input.checked;
    if(edited&&!await decide('Cambiare il contenuto?','Rigenerando il testo perderai le modifiche occasionali.','Rigenera')){
      input.checked=!on;return;
    }
    const selected=new Set(chosen),more={...extras};
    const withLink=key==='payment'?on:includeLink;
    if(key!=='payment'){
      if(Object.hasOwn(more,key))more[key]=on;else if(on)selected.add(key);else selected.delete(key);
    }
    try{
      const built=build(draft,sourceText,previous,[...selected],more,withLink);
      includeLink=withLink;
      chosen=selected;extras=more;fill(built);
    }catch(error){input.checked=!on;valid=false;failed=true;gate();$('#retry').hidden=false;throw error}
  }
  async function prepare(){
    const lang=$('#lang').value;
    if(edited&&!await decide('Rigenerare il testo?','Le modifiche occasionali saranno sostituite.',
        lang===cmd.lang?'Rigenera bozza':lang==='ENG'?'Rigenera in inglese':'Rigenera in italiano')){
      restore();valid=!!draft&&!failed;gate();return;
    }
    valid=false;gate();
    const next={...command(g,k,'draft'),lang,played:!!$('#played')?.checked,
      cancellationVerified:!!$('#cancelOK')?.checked,refundVerified:!!$('#refundOK')?.checked,sent:$('#sent')?.value||null};
    const old=$('#old')?.value.trim();
    if(!draft&&(review&&!next.played||cancel&&!next.cancellationVerified||refundCheck&&!next.refundVerified||change&&!old))return;
    const oldText=$('#body');
    if(oldText)oldText.readOnly=true;
    const locked=[...detail.querySelectorAll('input,select')];
    locked.forEach(c=>c.disabled=true);
    let built,options,plain;
    try{
      if(k==='request'&&draft&&!next.sent)throw Error('Indica l’ora effettiva di invio.');
      const result=await api('Act',next);
      const raw=k==='summary'?await source(k,g.id,next.lang):'';
      if(!alive())return;
      plain=result.choices.find(m=>m.kind===k).plain;
      options=plain?result.choices.filter(m=>m.kind!==k&&m.plain):[];
      const selected=new Set([k]);
      for(const {kind,deferredUntil} of options){
        const suggested=kind==='review'||(kind==='members-reminder'&&['reminder','paid'].includes(k));
        if(draft?chosen.has(kind):suggested&&!deferredUntil)selected.add(kind);
      }
      const more=plain?extras:{useful:false,directions:false};
      built=build(result,raw,old,[...selected],more);
      Object.assign(cmd,next,{ticket:result.ticket});
      draft=result;chosen=selected;sourceText=raw;previous=old;extras=more;
      if($('#sent'))$('#sent').value=result.when;
      accepted=snapshot();valid=true;failed=false;$('#retry').hidden=true;
    }catch(error){
      if(!alive())return;
      failed=true;delete cmd.ticket;restore();$('#retry').hidden=false;
      throw error;
    }finally{
      locked.forEach(c=>c.disabled=false);
      if(oldText)oldText.readOnly=false;
    }
    $('#preview').innerHTML=`${k==='request'?`<div class="box"><b>Termine · ${draft.deadline}</b>
${draft.abbreviated?'Abbreviato all’inizio della partita.':'Massimo 36 ore consecutive.'}</div>
     ${draft.expired?'<p class="warn">Termine già trascorso. Registra solo una richiesta effettivamente inviata.</p>':''}
     ${draft.abbreviated?'<label class="warn urgent"><input id="short" type="checkbox"> Confermo il termine abbreviato perché la partita inizia prima delle 36 ore.</label>':''}`:''}
      ${draft.choices.some(m=>!m.plain)?'<p class="warn">I modelli personalizzati si usano singolarmente per conservare i testi originali.</p>':''}
      ${options.length||game&&plain?`<fieldset><legend>Contenuto · ${names[k]}</legend>
        ${options.map(({kind,deferredUntil})=>toggle(kind,names[kind]+(deferredUntil?' · rinviata al '+deferredUntil+' · seleziona per anticipare':''),chosen.has(kind))).join('')}
        ${game&&plain?toggle('useful','Informazioni utili',extras.useful)+toggle('directions','Indicazioni stradali',extras.directions):''}
        </fieldset>`:''}
      ${k==='photos'&&g.requested?'<p>Recensione già richiesta. La bozza contiene solo le foto.</p>':''}
      <fieldset id="payment" hidden></fieldset>
      <div class="bar"><label for="body">Anteprima · Modifica testo</label>${btn('expand','Espandi')}</div>
      <textarea id="body" autocomplete="off" rows="12"></textarea>
      <p id="length"></p><p id="validation" role="alert"></p>
      <button data-action="check" class="primary launch" ${!g.number?'disabled':''}>
        <svg width="22" height="22" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true"><path d="M4 17a10 10 0 1 1 4 4l-6 1z"/><path d="M7 8c0 4 5 9 9 9l2-3-4-2-1 2-3-3 2-1-2-4z"/></svg>Apri WhatsApp</button>
      <div id="go"></div>
      <div class="split copies">${btn('copy','Copia testo')}${btn('number','Copia numero')}</div>
      <div id="outcomes"></div>
      <p>Solo dopo l’invio manuale dal profilo Business</p>
      <div class="tools">${btn('sent','Segna come inviato',k,true)}</div>`;
    detail.querySelector('[data-action=number]').disabled=!g.number;
    fill(built);
  }
  detail.oninput=e=>{
    if(controls.includes(e.target)){
      valid=!!draft&&!failed&&snapshot().every((value,i)=>value===accepted[i]);gate();
    }
  };
  detail.onchange=e=>{
    const t=e.target;
    if(controls.includes(t))run(prepare);
    if(t.dataset.block)run(()=>block(t));
    if(t.name==='close'){if(t.checked)leaveOpen.delete(t.value);else leaveOpen.add(t.value)}
    if(t.id==='short'||t.name==='close')gate();
  };
  detail.onclick=e=>{
    const button=e.target.closest('button'),action=button?.dataset.action;if(!action)return;
    if(action==='expand'){
      const expanded=$('#body').classList.toggle('expanded');
      button.textContent=expanded?'Riduci':'Espandi';button.setAttribute('aria-expanded',expanded);return;
    }
    run(async()=>{
      if(action==='retry')return prepare();
      if(action==='number')return copy('+'+g.number);
      if(problem())throw Error(problem());
      const text=$('#body').value.trim();
      const check={...cmd,...extras,abbreviated:!!$('#short')?.checked,op:action==='sent'?'sent':'check',
        included:active(),close:outcomes()};
      if(action==='sent'&&!check.close.length){gate();return}
      // Reserve a tab on the gesture. No recipient or text reaches it before revalidation.
      const tab=action==='check'&&!demo?window.open('about:blank','_blank'):null;
      if(tab)tab.opener=null;
      const inputs=[...detail.querySelectorAll('input,select,textarea,button')].filter(c=>!c.disabled);
      inputs.forEach(c=>c.disabled=true);
      try{
        if(action==='sent')return await record(check);
        await api('Act',check);
        if(!alive()||!valid||$('#body').value.trim()!==text){tab?.close();return}
        if(action==='copy')return await copy(text);
        if(tab&&!tab.closed){tab.location.replace(shared.url(g.number,text));return}
        const a=document.createElement('a');a.textContent=demo?'Simula apertura · bloccata':'Apri chat · verifica Business ↗';a.className='primary';
        a.href=demo?'#':shared.url(g.number,text);a.rel='noopener noreferrer';a.target='_blank';
        const expires=performance.now()+30000;
        a.onclick=ev=>{
          if(demo)ev.preventDefault();
          if(performance.now()>expires){ev.preventDefault();notice('Ripeti Apri WhatsApp per ricontrollare i dati.')}
          a.hidden=true;
        };
        $('#go').replaceChildren(demo?'Demo · nessun invio. ':'Il browser richiede un altro tocco dopo il controllo. ',a);
        a.scrollIntoView({block:'nearest'});
      }catch(error){
        tab?.close();
        if(alive()){failed=true;valid=false;$('#retry').hidden=false}
        throw error;
      }finally{inputs.forEach(c=>c.disabled=false);if(alive())gateAfterRequest()}
    });
  };
  function gateAfterRequest(){if(!valid)gate()}
  await prepare();
}
if($('#models'))$('#models').onclick=()=>run(async()=>{
  show('Modelli dei messaggi',`<div class="split"><label>Tipo<select id="type">${options(types)}</select></label>
    <label>Lingua<select id="language"><option>ITA</option><option>ENG</option></select></label></div>
    <label>Modello · solo testo generale<textarea id="pattern" maxlength="3000"></textarea></label>
    <p>Per i testi vincolati lascia {originale} da solo su una riga. Aggiungi testo prima o dopo. Nessun recapito o link personale.</p>
    <details><summary>Segnaposto disponibili</summary>
      <p>Testi: {originale} {nome} {formula} {metodo} {indicazioni} {firma}<br>
      Data e ora: {data} {ora} {arrivo} {termine}<br>Numeri: {durata} {giocatori} {mancanti} {caparra}<br>
      URL: {link} per il tesseramento. Le righe con dati facoltativi assenti vengono omesse.</p></details>
    <div class="tools">${btn('reset','Ripristina originale')}${btn('save','Salva modello','',true)}</div>
    <h3 id="rev"></h3><pre id="sample"></pre>`);
  let model;
  function preview(){
    const d={language:model.lang,referente:'Alex Demo',date:'18/06/2030',time:'15:00',participants:12,registered:8,
      type:'Adulti',depositDate:'18 giugno',depositDateEn:'18 June',minutes:90,address:'[indirizzo del campo]',paid:true,reviewUrl:'[link recensione]',albumUrl:'[link album]',duration:model.lang==='ENG'?'1 hour and 30 minutes':'1 ora e 30 minuti',caparra:'30,00€',caparraEn:'30.00 EUR',paymentMethod:'Satispay',tesseramentoUrl:'[link tesseramento]'};
    const deadline='17/06/2030 20:00';
    const original=message(model.kind,d,deadline,'[Testo ufficiale · '+names[model.kind]+']','10');
    try {$('#sample').textContent=render({...model,body:$('#pattern').value},d,deadline,original)}
    catch(error){$('#sample').textContent=error.message}
  }
  async function load(){
    model=await api('ModelText',{kind:$('#type').value,lang:$('#language').value,body:'-',revision:0});
    $('#pattern').value=model.body;$('#rev').textContent='Anteprima fittizia · rev. '+model.revision;
    preview();
  }
  detail.onchange=e=>{if(e.target.tagName==='SELECT')run(load)};
  detail.oninput=e=>{if(e.target.id==='pattern')preview()};
  detail.onclick=e=>{
    if(e.target.dataset.action==='reset'){$('#pattern').value='{originale}';preview()}
    if(e.target.dataset.action==='save')run(async()=>{
      if(!model||model.kind!==$('#type').value||model.lang!==$('#language').value)throw Error('Ricarica il modello selezionato.');
      await api('ModelText?save=true',{...model,body:$('#pattern').value});await load();notice('Modello salvato.',true);
    });
  };
  await load();
});
run(list);
})();
