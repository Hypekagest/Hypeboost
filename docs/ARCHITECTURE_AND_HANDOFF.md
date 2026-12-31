# HypeBoost — Architecture, Engineering Handoff & AI Agent Guide

> **Author / Owner:** Hypekagest (`andrea.sponchiado95@gmail.com`)  
> **Repository:** `https://github.com/Hypekagest/Hypeboost`  
> **Current Milestone:** `v4.1.0` (Holy Grail Gaming Suite + Windows 11 Fluent Dark UI + Opt-In RyzenTuner Bridge & Bottleneck Live)  
> **Target Runtime:** `.NET 10` (`net10.0-windows`, WPF + WinForms Tray, x64, `AllowUnsafeBlocks=true`)  
> **Companion Project:** `f:\src\RyzenTuner` (v5.1.x, `.NET 10` WPF — AMD Ryzen CPU/RAM/Radeon hardware tuning)

---

## 1. Mission & Architectural Boundary

**HypeBoost** is a clean-room, **100% Zero-WinRing0, zero kernel driver, anti-cheat safe** Windows 10/11 gaming optimization & telemetry suite designed for universal PC hardware (Intel + AMD CPUs, AMD Radeon + NVIDIA GeForce + Intel Arc GPUs).

**Strict separation of responsibilities with `RyzenTuner`:**
- **`HypeBoost` owns the OS, process, game-config, shader cache, and frametime/stutter layers**: process closing/restraint, Dynamic ProBalance, 0.5 ms Timer Resolution, Standby RAM Purge, reversible OS Gaming Audit, multi-drive game discovery, per-game FSO/CFG/Defender/CPU Affinity/Upscaler inspection, Multi-Game Config Optimizer, ETW FPS/1% Low/Micro-HUD, A/B Benchmark, and Stuttermeter.
- **`RyzenTuner` owns the AMD silicon/hardware layer**: PBO2, Curve Optimizer, Curve Shaper, Hybrid OC, VRM/LLC, DRAM timings/stability, and AMD Radeon ADLX GPU tuning.
- Both apps coexist cooperatively (isolated ETW session names, mutually protected processes, X3D Dual-CCD power plan awareness, and an **opt-in** local Named Pipe IPC Bridge).

---

## 2. Evolution Timeline (What Has Been Built)

| Version | Key Deliverables |
| :--- | :--- |
| **v2.0** *(legacy `.NET 4.8`)* | Restored & modernized original WPF booster; fixed white-on-white `ComboBox`/`ListBox` templates; renamed repo folder to `HypeBoost`; tagged `v2.0` on GitHub as `Hypekagest`. |
| **v3.0** *(Fase 1 + Fase 2)* | Migrated to `.NET 10` WPF modular layout (`Models/`, `Services/`, `Views/`). Added `SecurityHelper` (HTTPS GitHub host pinning, de-elevated browser/folder launch, `System32` binary resolution), `GameBoostProService` (0.5 ms timer, ISLC Standby RAM purge, `BelowNormal` + tail-core restraint with PID-reuse guard, reversible 3-state OS Audit), `GlobalHotkeyService`, `StartupTaskService`, `FrametimeMonitorService` (`HypeBoostFpsEtw`), `StutterFlightRecorderService` (16 MB zero-alloc ring buffer, `HypeBoostStutterEtw`/`HypeBoostKernelStutterEtw`, 1-click culprit `Limita`/`Chiudi`), `InGameAbBenchmarkService` (vetoes 1%/0.1% low regressions), `GamingOverlayWindow` (click-through Micro-HUD), and `BottleneckAuditService` (`cfgmgr32.dll` ReBAR/SAM, VBS/HVCI, display Hz). |
| **v3.1** *(FPS & Hardware Aware)* | Added real CPU P-core/E-core topology via `GetLogicalProcessorInformationEx`, GPU Architecture & Upscaler Advisor (e.g., RX 6900 XT RDNA 2 → `FSR 3.1` vs FSR 4 INT8 overhead warning, RDNA 4 FP8, RTX DLSS+Reflex, Arc XeSS), Call of Duty config optimizer with automatic `.hypeboost.bak` backup, per-game FSO toggle, plus reversible `NetworkThrottlingIndex`, `GameDVR`, `PCIe ASPM`, and `GPU MSI Mode` OS checks. Fixed implicit dark `ListBox` style globally. |
| **v4.0** *(Full Holy Grail + Fluent UI)* | Added **Dynamic ProBalance** (auto-restrains background CPU spikes >12%), **USB Selective Suspend OFF** & **Mouse Acceleration 1:1 Raw OFF** (live `SPI_SETMOUSE`), **Shader Cache Doctor** (AMD/NVIDIA/DirectX live scan + 1-click clean), **Top Driver DPC Watch** in Stuttermeter, **Per-Game Control Center** (Anti-Cheat detection, per-`.exe` Exploit Protection CFG override, per-folder Windows Defender exclusion with broad-root guardrail, per-game P-Core / Primary-CCD CPU affinity, Upscaler DLL Inspector with strict single-player-only local DLL swap & `.hypeboost.bak` backup), **Multi-Game Config Optimizer Hub** (CoD BO6/Warzone `@0;...` + `.txt0/.txt1` mirror sync + `CorpseLimit`/`BloodLimit`/`SubdivisionLevel`/`ClutterMaxDist`, UE4/UE5 `Engine.ini` VRAM-aware `PoolSize`, Fortnite, Apex Legends, CS2 + *"Applica & A/B"* workflow), **Windows 11 Fluent Dark UI Redesign (Option C)** with Home Dashboard, Bento KPI grid, native Toggle Switches, monochrome `Segoe Fluent Icons`, live 4-accent theme switcher (`Indigo`, `Crimson`, `Emerald`, `Amber`), collapsible terminal strip, bottom hardware status bar, and **persistent multi-drive (`C:`–`Z:`) game discovery cache** (`discovered_games_cache.json`). |
| **v4.1** *(Option 3 — Opt-In Ecosystem & Bottleneck Live)* | Implemented **strictly opt-in** (default OFF in Settings) **Live CPU vs GPU Bottleneck Detector** (`BottleneckTelemetryService.cs` — native PDH `\GPU Engine(*engtype_3D*)\Utilization Percentage` + `GetSystemTimes`, zero overhead when OFF, live badge in View 4 + optional Micro-HUD pill) and **Opt-In Local Named Pipe IPC Bridge** (`HypeBoost_RyzenTuner_IPC_v1`): `RyzenTunerBridgeService.cs` client in HypeBoost (with CPU/GPU sub-toggles & *"Testa Connessione Bridge"* in *Impostazioni*) + `HypeBoostBridgeServer.cs` server in `RyzenTuner` (restricted `PipeSecurity` ACL to current user SID & Administrators, wired cleanly into existing P1-22 pre-game desktop snapshot + `ALL (GAME)` CPU override + Radeon ADLX / NVIDIA GPU profile sync & restore without duplicating Game-Boost). |

---

## 3. Repository & Module Map

```text
f:\src\HypeBoost\
├── App.xaml / App.xaml.cs                  # Windows 11 Fluent Obsidian design system, ToggleSwitch, dark templates, --startup handling
├── MainWindow.xaml / MainWindow.xaml.cs    # 6-view shell: Home, Boost & Liste, FPS/HUD/Stutter, Game-Boost & OS, Centro Giochi, Impostazioni
├── HypeBoost.csproj                        # net10.0-windows, PerMonitorV2 DPI, x64, System.ServiceProcess.ServiceController 8.0.1
├── app.manifest                            # requireAdministrator, Win10/11 compatibility GUID (no DPI block to avoid WFO0003)
├── config.json                             # Embedded + GitHub-updatable curated process/service/protected database
├── Models/
│   ├── HypeModels.cs                       # Settings, Profiles, Snapshot, GameBoostSettings, OsGamingBackupState, DiscoveredGameInfo, Item
│   └── PerfModels.cs                       # HudOverlaySettings, InGameAbSession/Report, Stuttermeter structs, CpuTopologyInfo, GpuHardwareInfo, ShaderCacheFolderInfo, UpscalerDllInfo, DpcDriverStat, GameConfigOptimizationPlan
├── Services/
│   ├── Engine.cs                           # Core Boost/Restore orchestrator, grouped gentle window close, dependent service stop/reverse start
│   ├── SecurityHelper.cs                   # HTTPS GitHub pinning, de-elevated explorer.exe opener, System32 paths, SHA-256, ACL staging
│   ├── NativeHelper.cs                     # GlobalMemoryStatusEx, DWM dark frame + Win11 rounded corners, GetLogicalProcessorInformationEx P-core topology & affinity masks, GPU/VRAM/Upscaler classifier, powrprof ASPM/USB, SPI_SETMOUSE, NtQueryInformationProcess(60), CreateProcessWithTokenW de-elevated relaunch
│   ├── ThemeService.cs                     # Live DynamicResource accent switcher (Indigo / Crimson / Emerald / Amber)
│   ├── GameBoostProService.cs              # 0.5 ms NtSetTimerResolution, Standby RAM purge (60s cooldown), Background Restraint, Dynamic ProBalance, Per-Game CPU Affinity, 11 reversible OS Gaming Audit checks (3-state automatic backup)
│   ├── ShaderCacheService.cs               # AMD / NVIDIA / DirectX shader cache scanner & 1-click safe cleaner
│   ├── PerGameControlService.cs            # Per-exe CFG (Set-ProcessMitigation), Defender folder exclusion (Add-MpPreference + system-root guardrail), Anti-Cheat detector, Upscaler DLL inspector & anti-cheat-guarded swap/restore
│   ├── GameConfigOptimizerService.cs       # Multi-Game Optimizer (CoD :0.0/@0;/txt0+txt1 mirrors, UE4/UE5 Engine.ini, Fortnite, Apex, CS2) + per-game FSO toggle
│   ├── GameDiscoveryService.cs             # Multi-drive (C–Z) + multi-store (Steam HKCU/HKLM/VDF, Epic, GOG, Ubisoft, EA, Xbox, Battle.net/Uninstall DisplayIcon) + persistent JSON cache
│   ├── BottleneckAuditService.cs           # GPU Upscaler Advisor, PCIe ReBAR/SAM (cfgmgr32.dll), VBS/HVCI, display Hz + cap advice, RAM hogs, CoD workers
│   ├── BottleneckTelemetryService.cs       # Opt-in live PDH GPU 3D % vs CPU % Bottleneck Detector (zero overhead when disabled)
│   ├── RyzenTunerBridgeService.cs          # Opt-in Named Pipe IPC client (HypeBoost_RyzenTuner_IPC_v1) for CPU/GPU gaming profile sync
│   ├── FrametimeMonitorService.cs          # Isolated ETW session (HypeBoostFpsEtw) for live Avg / 1% Low / 0.1% Low / P99 / Stutter %
│   ├── StutterFlightRecorderService.cs     # 16 MB zero-alloc ETW flight recorder (HypeBoostStutterEtw / HypeBoostKernelStutterEtw), root-cause scoring, Top Driver DPC Watch
│   ├── InGameAbBenchmarkService.cs         # Objective A/B comparator (vetoes 1%/0.1% low regressions, cross-game, <5 samples) + Markdown export
│   ├── GameWatcher.cs                      # Auto-Boost / Auto-Restore game process watcher
│   ├── GlobalHotkeyService.cs              # Ctrl+Alt+B (Boost), Ctrl+Alt+R (Standby RAM), Ctrl+Alt+H (Micro-HUD)
│   ├── StartupTaskService.cs               # Elevated Windows Task Scheduler registration (--startup)
│   └── TrayHelper.cs                       # WinForms System Tray integration
├── Views/
│   └── GamingOverlayWindow.xaml(.cs)       # Click-through WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOPMOST Micro-HUD
└── docs/
    └── ARCHITECTURE_AND_HANDOFF.md         # This document

f:\src\HypeBoost.Tests\                     # Standalone STA .NET 10 automated verification suite (155 assertions)
f:\src\RyzenTuner\Services\HypeBoostBridgeServer.cs  # Opt-in ACL-restricted Named Pipe IPC server in RyzenTuner
```

---

## 3b. Opt-In IPC Bridge Protocol (`HypeBoost_RyzenTuner_IPC_v1`)

- **Opt-In Guarantee**: Both `HypeBoost` (`Settings.EnableRyzenTunerBridge = false`) and `RyzenTuner` (`AppSettings.EnableHypeBoostBridge = false`) ship with the bridge **disabled by default**. No pipe is created or connected unless explicitly enabled in Settings.
- **Security**: `HypeBoostBridgeServer` uses `NamedPipeServerStreamAcl.Create` with a `PipeSecurity` ACL restricted solely to `WindowsIdentity.GetCurrent().User` and `BuiltinAdministratorsSid`. No TCP/UDP sockets are opened.
- **Transport**: Single-line UTF-8 JSON request/response (`\n`-delimited), 400 ms client connect timeout, non-blocking fallback if RyzenTuner is closed.
- **Commands**:
  - `PING` → returns `{ Success, ServerApp, ServerVersion, Message }`.
  - `ENGAGE_GAMING` (`GameName`, `EnableCpuProfile`, `EnableGpuProfile`) → captures pre-game CPU/GPU desktop snapshots in RyzenTuner, applies `ALL (GAME)` CPU override and/or Radeon ADLX / NVIDIA GPU gaming profile (never starts RyzenTuner's own Game-Boost to avoid OS-layer duplication).
  - `DISENGAGE_GAMING` → restores exact pre-game CPU & GPU desktop profiles in RyzenTuner.

---

## 4. Non-Negotiable Engineering Invariants (Rules for Contributors & AI Agents)

1. **Zero Kernel Drivers / 100% Anti-Cheat Safe**:
   - NEVER bundle `WinRing0`, unsigned drivers, or DLL injection into running games.
   - `PerGameControlService.SwapUpscalerDll` MUST ALWAYS refuse any game where `HasAntiCheat == true`.
2. **Reversible Mutations & Automatic Backups**:
   - Registry tweaks use a **3-state automatic backup** (`Present`, `Absent`, `Unknown`) stored in `%LocalAppData%\HypeBoost\os_gaming_backup.json`. If reading the original state returns `Unknown`, abort — NEVER delete a key without proof it was absent.
   - `WindowsOsRegistryStore.WriteValue` tries `OpenSubKey(..., writable: true)` BEFORE `CreateSubKey` so `HKLM\SYSTEM\CurrentControlSet\Enum\PCI\...` writes don't fail on SYSTEM-owned parents.
   - Game config edits ALWAYS create `<file>.hypeboost.bak`, refuse to silently overwrite `ReadOnly` files, and support 1-click restore.
   - **Terminology note (Italian UI/docs):** always write *"backup automatico"*, never *"backup atomico"*.
3. **WPF Dark-Theme & Layout Discipline**:
   - `App.xaml` defines full dark `ControlTemplate`s for `ListBox`, `ListBoxItem`, `ComboBox`, `ComboBoxItem`, `TextBox`, `RichTextBox`, `ToggleSwitch`, `TabControl`, `Button`, `ScrollBar`. NEVER add an unstyled control that can fall back to Aero2 white (`#FFFFFFFF`).
   - NEVER place a wrapping text `StackPanel` followed by a right-aligned button/toggle inside a `DockPanel` (the text stretches left and pushes controls off-screen). ALWAYS use a 2-column `Grid` (`Width="*"` + `Width="Auto"`).
   - Color semantics for toggles: **Green = ON (active)**, **Amber = OFF (disabled/overridden)** — never green when disabled.
   - Always use `DynamicResource` for accent brushes (`AccentBrush`, `AccentHoverBrush`, `AccentSoftBg`, `AccentSoftBorder`, `AccentTextBrush`) so `ThemeService` live-switching updates all views instantly.
4. **ETW & Coexistence Isolation**:
   - Keep HypeBoost ETW sessions named `HypeBoostFpsEtw`, `HypeBoostStutterEtw`, `HypeBoostKernelStutterEtw` so they never collide with `RyzenTuner`.
   - Protect `hypeboost`, `ryzentuner`, `ryzentuner.smuhost`, and all anti-cheat services in `ImmutableProtectedProcesses`.
   - Never force High Performance power plan on Dual-CCD Ryzen X3D CPUs (Balanced is required for 3D V-Cache core parking).
5. **Security**:
   - All external URLs/folders opened from the elevated process MUST go through `SecurityHelper.OpenHttpsUrlDeElevated` / `OpenLocalPathDeElevated` (`explorer.exe`).
   - All PowerShell helper invocations (`Set-ProcessMitigation`, `Add-MpPreference`) MUST use `SecurityHelper.System32Exe(...)`, validate inputs strictly, and pass arguments via `ProcessStartInfo.ArgumentList`.
   - Never exclude broad system roots (`C:\`, `C:\Windows`, `C:\Program Files`) from Windows Defender.
6. **Git Identity**:
   - Always commit/tag/push as `Hypekagest <andrea.sponchiado95@gmail.com>`.

---

## 5. Build & Verification Commands

```powershell
# Standard build + automated verification suite (Release)
dotnet build f:\src\HypeBoost.Tests\HypeBoost.Tests.csproj -c Release --no-restore
& f:\src\HypeBoost.Tests\bin\Release\net10.0-windows\HypeBoost.Tests.exe
```

- **Offline/sandbox NuGet restore note:** if `dotnet restore` cannot access `%APPDATA%\NuGet\NuGet.Config`, pass a local `nuget.config` pointing to `C:\Users\andre\.nuget\packages` and override `$env:APPDATA` + `$env:NUGET_PACKAGES`.
- **File lock note:** if `HypeBoost.exe` is running in the System Tray, MSBuild cannot overwrite `bin\Release\net10.0-windows\HypeBoost.exe`. Close it from the tray icon (*Esci*) before building Release.

---

## 6. Roadmap & High-Leverage Improvements for Next Engineers / AI Agents

1. **Real Desktop QA Matrix (Admin + Live 3D Games)**:
   - Unit tests cover 155 pure/simulated + live Named Pipe loopback assertions; live desktop verification is still recommended after major releases for: ETW capture over DX12/Vulkan borderless fullscreen games, click-through Micro-HUD multi-monitor DPI scaling, real `Set-ProcessMitigation` / `Add-MpPreference` UAC flows, live PDH GPU 3D counters, and `HypeBoost ↔ RyzenTuner` end-to-end Boost → Restore loops.
3. **Future Feature Ideas (Zero-Placebo Only)**:
   - **Per-Game Auto-Profile Switcher**: bind a specific HypeBoost process profile (e.g. *Competitivo* vs *Gaming + Streaming*) to each monitored game.
   - **JSON-Driven Community Game Config Recipes**: load extra game optimizer recipes (Valorant, Battlefield, Cyberpunk 2077, Escape from Tarkov `local.ini`/`graphics.ini`) from a signed/HTTPS-pinned `game_recipes.json` on GitHub.
   - **PresentMon / Frametime Graph Sparkline**: lightweight live frametime stability polyline in View 4 (zero-alloc WPF `StreamGeometry` or `WriteableBitmap`, <0.2% CPU).
   - **Steam / Battle.net / Epic Game Icon Extraction**: extract real `.exe` icons (`Icon.ExtractAssociatedIcon`) in `GameDiscoveryService` for the Home & Centro Giochi cards.
   - **CI Automated Test Gate**: run `HypeBoost.Tests.exe` inside `.github/workflows/release.yml` before packaging release ZIP + `SHA256SUMS.txt`.
