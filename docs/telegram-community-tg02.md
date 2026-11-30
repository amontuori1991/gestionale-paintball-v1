# TG02 — Persistenza Community Telegram

## Perimetro
Modulo separato nello schema PostgreSQL `telegram_community`. Nessun dato di produzione viene modificato da questa PR: `TelegramCommunitySchema.EnsureAsync` non è invocato all'avvio, non esiste ancora un webhook o un worker, e non si deve abilitare Telegram su Render.

## Dati
- users: ID Telegram del referente, data creazione, flag blocco. Nessun nome, telefono o dato dei minori.
- matches: categoria Adulti/Kids, inizio assoluto UTC, durata, scadenza a T-24h, codice formula, listino e prezzo proposto, capacità predefinita 16, stato e collegamento opzionale univoco a Partite.
- participants: un solo record per partita/referente; quantità 1–16; stati active, waiting, withdrawn. La lista d'attesa è rappresentata dallo stato waiting, evitando due registrazioni concorrenti per lo stesso utente.
- processed_updates: ID aggiornamenti per idempotenza.
- notifications: outbox persistente, chiave deduplica e lease per i futuri tentativi.
- audit_log: eventi e riferimenti, senza testo integrale dei messaggi.

Lo schema verifica weekend secondo Europe/Rome, scadenza a 24 ore effettive, capacità e unicità. Il trigger aggiorna atomicamente il conteggio attivo al variare delle adesioni, con rollback se la capacità è superata. Il contatore non va scritto direttamente dal codice applicativo.

## Contratti per le fasi successive
- Creazione/adesione/rinuncia: transazione unica, lock della riga partita prima di ogni modifica partecipanti; aggiornamento dello stato e inserimento di audit/outbox nella stessa transazione. Una proposta sotto 8 scade a T-24h; una rinuncia che riporta sotto 8 dopo T-24h deve far scadere la proposta. Nessuna modifica autonoma delle adesioni dopo conferma; staff autorizzato per deroghe.
- Validazione formula e categoria: usare il catalogo reale, non prezzi hardcoded. Il prezzo memorizzato è una fotografia della proposta; se cambia prima della conferma, richiedere nuova accettazione. Extra e tornei che richiedono gestione particolare passano allo staff.
- Kids: solo il referente maggiorenne agisce; non memorizzare nomi/età/contatti dei bambini.
- Disponibilità: proposta non riserva il campo. Riutilizzare la logica di disponibilità e ricontrollarla prima della conferma. La conferma deve essere atomica con la creazione della prenotazione; prevenire sovrapposizioni anche con il percorso tradizionale. Il booking_id è un collegamento univoco, non una FK: nessuna nuova dipendenza di cancellazione sul gestionale; integrità del collegamento da garantire in TG08.
- Idempotenza: acquisizione update, effetti e outbox nella stessa transazione. Deduplica outbox non equivale a consegna Telegram exactly-once; gestire esiti incerti e retry senza duplicare azioni di business.
- Sicurezza: webhook con secret header, whitelist chat e autorizzazione staff per ID verificati; feature flag false finché non completati i test. Mai loggare token o payload sensibili. Definire cancellazione e retention prima della pubblicazione.
- L'inizializzazione schema va collegata in una fase successiva con strategia di migrazione versionata; IF NOT EXISTS permette il replay di TG02, non aggiorna automaticamente strutture future.

## Verifica
`dotnet build FullMetalPaintballCarmagnola/FullMetalPaintballCarmagnola.csproj`
`dotnet run --project tests/TelegramCommunity.Checks/TelegramCommunity.Checks.csproj`

Il secondo comando richiede PostgreSQL locale usa-e-getta su 127.0.0.1:55439, utente bonus_tests abilitato a creare DB, come i test Tornei. Crea un database casuale e lo elimina al termine. Non usa connection string del gestionale. Nessun comando va eseguito contro il DB di produzione.
