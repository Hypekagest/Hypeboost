# HypeBoost by Hypekagest

Sviluppo: apri HypeBoost.csproj in Visual Studio (come amministratore), scegli x64 e premi F5.
Non usare `dotnet build`/`dotnet publish` da terminale: per WinUI 3 serve l'MSBuild di Visual Studio.

Distribuzione (exe per gli amici): in Visual Studio, tasto destro sul progetto > Pubblica > Cartella,
destinazione win-x64, self-contained. Comprimi la cartella risultante in uno zip.

Data/config.json = lista di confronto (non appare nell'app: serve solo a classificare
consigliato / da valutare / critico i processi e servizi attivi che corrispondono).
Impostazioni e snapshot: %LocalAppData%\HypeBoost\
