# TG04 — Disponibilità e listino
Servizio interno, non esposto al pubblico e non ancora invocato dal bot.
- Catalogo letto mediante PricingCatalogService.GetReadOnlyCatalogAsync: stessa normalizzazione/default del gestionale, nessun salvataggio automatico; JSON non valido interrompe la lettura.
- Tutte le formule adulti/kids del catalogo sono rappresentate; tornei senza durata e formule con durata non valida richiedono intervento staff, non vengono proposti slot fittizi. Ricariche e caccia al coniglio sono extra, non partite autonome.
- Stessa funzione DisponibilitaCampoController.BuildGiorno per aperture, tramonto, prenotazioni non cancellate, margine e chiusure.
- Slot proposte a intervalli di 30 minuti, weekend, orizzonte sei mesi come pagina pubblica, inizio oltre T-24h (nuova proposta sotto il minimo). Fuso Europe/Rome, salvataggio UTC.
- Nessun blocco campo, nessuna scrittura di prenotazioni, nessuna chiamata Telegram. Verifica finale atomica della disponibilità e gestione conflitti ancora da realizzare in TG08; proposta non equivale a prenotazione.
- Prezzo e durata devono essere riconfermati se cambiano prima dell'approvazione; questa fase fornisce i dati correnti, non implementa il workflow.
- Test di calcolo e lettura listino su PostgreSQL temporaneo; nessuna modifica alle tabelle di produzione.
