# HypeBoost v4.0 — Holy Grail Gaming Suite by Hypekagest © 2026

Suite completa di ottimizzazione gaming per Windows 10/11 (**100% Zero-WinRing0**, nessun driver kernel, anti-cheat safe, universale per Intel + AMD e NVIDIA + Radeon).

> **Progettata per affiancare RyzenTuner**: `HypeBoost` prepara Windows, gestisce processi/affinità CPU, pulisce cache shader, ottimizza i config dei singoli giochi e misura FPS/1% Low/stutter in tempo reale; `RyzenTuner` resta dedicato al tuning hardware AMD (CO, PBO2, OC, DRAM, GPU).

## Novità v4.0 (Full Holy Grail Suite)

- **Centro Giochi & Profili per singolo titolo** (*Steam, Epic, Battle.net, GOG, EA, Ubisoft, XboxGames*):
  - **Rilevamento Anti-Cheat automatico** (*EasyAntiCheat, BattlEye, Ricochet, Vanguard, EA AntiCheat, VAC*).
  - **Exploit Protection CFG OFF per singolo `.exe`** (override sicuro `Set-ProcessMitigation`, mai globale) + **Esclusione Windows Defender** per cartella gioco (1-click reversibile, con blocco radici di sistema) + **Toggle FSO** per singolo eseguibile.
  - **Affinità CPU per singolo gioco**: *Default Windows*, *Solo P-Core* (Intel ibridi 12ª/13ª/14ª/Core Ultra) o *Solo CCD Primario 3D V-Cache* (Ryzen Dual-CCD X3D).
  - **Upscaler DLL Inspector** (*DLSS, DLSS FG, FSR 2/3/3.1+, XeSS*): rileva versione esatta e segnala DLL datate; consente lo **swap locale con backup automatico `.hypeboost.bak`** *esclusivamente* sui titoli single-player senza anti-cheat (blocco rigido zero-ban sui giochi protetti).
- **Dynamic ProBalance** (stile Process Lasso): durante il boost monitora picchi CPU in background (>12%) e limita temporaneamente i processi rumorosi su `BelowNormal` + core secondari, ripristinandoli quando tornano a riposo.
- **Shader Cache Doctor**: misura in tempo reale le cache **AMD Adrenalin**, **NVIDIA** e **Windows DirectX (`D3DSCache`)** con pulizia 1-click sicura post-aggiornamento driver.
- **Input Latency & DPC Watch**:
  - Nuovi tweak OS 1-click reversibili: **Sospensione Selettiva USB OFF** e **Accelerazione Mouse Windows (1:1 Raw) OFF** con applicazione live (`SPI_SETMOUSE`).
  - **Top Driver DPC Watch** integrato nello Stuttermeter per evidenziare subito i driver `.sys` più lenti.
- **Multi-Game Config Optimizer Hub + "Applica & A/B"**:
  - Supporta **Call of Duty**, **Unreal Engine 4/5 (`Engine.ini` auto-discovery VRAM-aware)**, **Fortnite**, **Apex Legends** e **Counter-Strike 2** — tutti con **backup automatico `.hypeboost.bak`**, guardia Sola Lettura, ripristino 1-click e avvio diretto del **Benchmark A/B** per verificare il guadagno sugli 1% Low.

## Novità v3.1 (FPS, GPU Advisor & Call of Duty)

- **GPU Architecture & Upscaler Advisor**: riconosce automaticamente vendor, architettura e VRAM della GPU primaria (es. **AMD RDNA 2 / RX 6900 XT** -> `FSR 3.1` vs avviso overhead INT8 di FSR 4; **RDNA 4** -> `FSR 4 FP8`; **RTX** -> `DLSS + Reflex`; **Intel Arc** -> `XeSS XMX`) + consiglio cap FPS in-game calibrato sugli Hz del monitor.
- **Ottimizzatore Config Giochi — Call of Duty (1-Click con backup automatico `.hypeboost.bak`)**:
  - Calcola `RendererWorkerCount` sui **core fisici P-core reali** (`GetLogicalProcessorInformationEx`, escludendo SMT/E-core e rispettando singolo CCD sui Ryzen Dual-CCD X3D).
  - Calibra `VideoMemoryScale` sulla VRAM reale (`0.60` ≤8 GB, `0.70` 10–12 GB, `0.80` ≥16 GB), ottimizza `AsyncCompute` e `GPUUploadHeaps`, rispetta i file in Sola Lettura e offre ripristino 1-click dal backup automatico.
- **Nuovi tweak OS Gaming reversibili (backup automatico a 3 stati)**:
  - `MMCSS NetworkThrottlingIndex` (`0xFFFFFFFF` anti-jitter rete), **GameDVR / cattura in background**, **PCIe Link State Power Management (ASPM)** e **GPU MSI Mode** (solo GPU primaria, mai controller dischi).
- **Toggle FSO per singolo gioco** (`Disable Fullscreen Optimizations`) nella vista *Giochi & Auto-Boost* preservando eventuali altri flag di compatibilità Windows.

## Base v3.0 (Fase 1 + Fase 2)

- **Migrazione a `.NET 10` WPF (`net10.0-windows`)** con architettura modulare (`Models/`, `Services/`, `Views/`).
- **Interfaccia scura moderna continua (`WindowChrome` + DWM dark frame)** con barra di navigazione laterale a 5 viste (*Boost & Liste*, *FPS, HUD & Stutter*, *Game-Boost & OS*, *Giochi & Auto-Boost*, *Impostazioni & Sicurezza*).
- **Game-Boost Pro**:
  - **Timer Resolution 0.5 ms** (`NtSetTimerResolution`) *solo* durante il boost, ripristinata all'uscita.
  - **Standby List RAM Purge** stile ISLC (manuale 1-click e automatica con cooldown 60s).
  - **Modalità `Chiudi` / `Limita` per singolo processo**: sposta browser/Discord/OBS a priorità `BelowNormal` e sui core secondari con ripristino esatto (guardia anti-riuso PID).
  - **Audit Gaming Windows 1-Click reversibile** (*MMCSS Gaming*, *Game Mode*, *MPO*, *HAGS*, *Power Plan* X3D-aware, *NetworkThrottlingIndex*, *GameDVR*, *PCIe ASPM*, *GPU MSI Mode*) con **backup automatico a 3 stati**.
- **Suite FPS, Micro-HUD, A/B & Stuttermeter (100% ETW nativo, anti-cheat safe)**:
  - **Monitor FPS / Frametime / 1% Low / 0.1% Low live** via ETW (`HypeBoostFpsEtw`).
  - **Gaming Micro-HUD click-through** personalizzabile (posizione, layout orizzontale/verticale, opacità, font, metriche) con toggle rapido **`Ctrl+Alt+H`**.
  - **Benchmark A/B Prima/Dopo** in-game con verdetto oggettivo su Avg FPS, 1% Low, 0.1% Low e P99 Frametime + export `.md`.
  - **Stuttermeter (ETW Flight Recorder 16 MB zero-alloc)** con sessioni isolate (`HypeBoostStutterEtw` / `HypeBoostKernelStutterEtw`) e pulsanti **1-click `"Limita"` / `"Chiudi"`** sul processo colpevole.
  - **Audit Colli di Bottiglia Hardware**: Resizable BAR / AMD SAM (`cfgmgr32.dll`), VBS/HVCI, refresh rate monitor, RAM hogs e `RendererWorkerCount` Call of Duty.
- **Sicurezza & Usabilità**:
  - `SecurityHelper`: link GitHub sempre aperti **de-elevati** tramite `explorer.exe`, pinning HTTPS sugli host GitHub per `config.json`/release, path assoluti `System32\schtasks.exe`.
  - **Game Discovery multi-store**: Steam, Epic Games, Battle.net, GOG, EA, Ubisoft, XboxGames.
  - **Hotkey globali**: `Ctrl+Alt+B` (Boost/Ripristina), `Ctrl+Alt+R` (Pulizia Standby RAM), `Ctrl+Alt+H` (Micro-HUD).
  - **Avvio automatico con Windows** tramite Task Scheduler (`--startup`) con riduzione in System Tray.
  - **Coesistenza cooperativa con `RyzenTuner`** e rilevamento automatico CPU **Dual-CCD X3D**.

## Compilazione

Requisiti: Windows 10/11 x64 e **.NET 10 SDK**.

```powershell
dotnet restore HypeBoost.csproj
dotnet build HypeBoost.csproj -c Release --no-restore
```

Output: `bin\Release\net10.0-windows\HypeBoost.exe`.

## Dati utente (`%LocalAppData%\HypeBoost\`)

- `profiles.json` (profili e selezioni, con modalità `Chiudi` / `Limita`)
- `settings.json` (impostazioni generali, Game-Boost Pro, Micro-HUD, giochi monitorati; migra automaticamente v2/v3)
- `os_gaming_backup.json` (backup originale a 3 stati delle chiavi di registro Windows)
- `ingame_ab_compare.json` (sessioni salvate del Benchmark A/B)
- `snapshot.json` (stato temporaneo durante il boost attivo)
- `crash.log` (eventuali errori non gestiti)
