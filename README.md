# HypeBoost v2.0 by Hypekagest

Ottimizzatore gaming per Windows 10/11 ispirato a *SmartClose*: cattura uno snapshot di sistema, chiude in sicurezza servizi e processi non necessari durante il gioco, imposta opzionalmente il piano energetico ad alte prestazioni e ripristina tutto al termine.

Un solo `.exe` leggero (~0,5–0,7 MB), nessuna installazione richiesta: utilizza `.NET Framework 4.8`, gia' incluso in Windows 10 (1903+) e Windows 11.

## Novita' principali (v2.0)

- **Ripristino de-elevato + argomenti**: i processi chiusi vengono riaperti con privilegi utente standard (tramite token di `explorer.exe`) preservando riga di comando e cartella di lavoro.
- **Chiusura sicura multi-processo**: per app come Chrome, Edge o Discord invia prima `CloseMainWindow` a tutte le finestre; se una finestra resta aperta (es. salvataggio in attesa), salta l'intero gruppo senza terminare i worker in background.
- **Dipendenze servizi & diagnostica PPL**: ferma prima i servizi dipendenti non protetti e li riavvia in ordine inverso al ripristino; segnala chiaramente i servizi protetti da Windows (PPL/TrustedInstaller).
- **Snapshot atomici & misura RAM reale**: scrittura atomica (`snapshot.json.tmp`), chiusura corretta di tutti gli handle `Process`, calcolo RAM fisica liberata tramite `GlobalMemoryStatusEx` e memoria privata per gruppo.
- **Profili & Preset**: profili multipli salvati in `%LocalAppData%\HypeBoost\profiles.json` con preset *Competitivo*, *Gaming + Streaming* e *Leggero*.
- **Ricerca, filtri, ordinamento e colonne informative**: CPU %, memoria privata, livello, tooltip con descrizione/produttore.
- **Power Plan & Auto-Boost + System Tray**: cambio automatico piano energetico (*Prestazioni Eccellenti / Elevate*), monitoraggio giochi Steam/Epic/custom, icona nella tray di sistema.
- **Terminale avanzato & aggiornamenti GitHub**: copia/esporta/pulisci log, aggiornamento `config.json` e controllo release da GitHub.

## Compilazione

Apri `HypeBoost.csproj` in Visual Studio 2022+ in modalita' `Release` (`Compila > Compila soluzione`) oppure da terminale:

```powershell
dotnet restore HypeBoost.csproj
dotnet build HypeBoost.csproj -c Release --no-restore
```

Output: `bin\Release\net48\win-x64\HypeBoost.exe`.

## Risoluzione SmartScreen e verifica integrita'

Poiche' l'eseguibile non e' firmato con certificato commerciale e richiede privilegi amministratore per gestire i servizi di Windows, Windows SmartScreen puo' mostrare un avviso al primo avvio.
Usa la GitHub Action in `.github/workflows/release.yml` per generare release pubbliche accompagnate da `SHA256SUMS.txt` verificabili rispetto al codice sorgente.

## Dati salvati

Tutti i file utente sono salvati in `%LocalAppData%\HypeBoost\`:
- `profiles.json` (profili e selezioni; migra automaticamente eventuale `selection.json`)
- `settings.json` (impostazioni ed elenco giochi Auto-Boost)
- `snapshot.json` (stato temporaneo durante il boost attivo)
- `config.json` (opzionale, se scaricato da GitHub; altrimenti usa il `config.json` accanto all'exe o quello incorporato)
- `crash.log` (eventuali errori non gestiti)
