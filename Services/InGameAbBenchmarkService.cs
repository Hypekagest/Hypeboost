using System.Globalization;
using System.IO;
using System.Text;

namespace HypeBoost;

/// <summary>
/// In-game A/B session recorder &amp; objective comparator (ETW PresentMon metrics).
/// Compares Session A (before boost) vs Session B (with HypeBoost) prioritizing 1% / 0.1% lows.
/// </summary>
public sealed class InGameAbBenchmarkService
{
    private readonly object _sync = new();
    private readonly string _storagePath;

    private bool _isRecording;
    private string _activeSlot = "A";
    private string _activeProfileSummary = "";
    private int _targetDurationSec = 60;
    private DateTime _recordingStartUtc;
    private string _detectedGameName = "";

    private readonly List<double> _avgFps = new();
    private readonly List<double> _low1 = new();
    private readonly List<double> _low01 = new();
    private readonly List<double> _p99Ft = new();
    private readonly List<double> _stutter = new();
    private readonly List<long> _availRam = new();
    private readonly List<double> _timerMs = new();

    public InGameAbBenchmarkService(string appDir)
    {
        _storagePath = Path.Combine(appDir, "ingame_ab_compare.json");
    }

    public bool IsRecording { get { lock (_sync) return _isRecording; } }
    public string ActiveSlot { get { lock (_sync) return _activeSlot; } }
    public int RecordedSampleCount { get { lock (_sync) return _avgFps.Count; } }
    public int TargetDurationSeconds { get { lock (_sync) return _targetDurationSec; } }

    public void StartRecording(string slot, string profileSummary, int targetDurationSeconds = 60)
    {
        lock (_sync)
        {
            _activeSlot = string.Equals(slot, "B", StringComparison.OrdinalIgnoreCase) ? "B" : "A";
            _activeProfileSummary = string.IsNullOrWhiteSpace(profileSummary) ? "Custom" : profileSummary.Trim();
            _targetDurationSec = Math.Clamp(targetDurationSeconds, 15, 300);
            _recordingStartUtc = DateTime.UtcNow;
            _detectedGameName = "";
            ClearBuffersLocked();
            _isRecording = true;
        }
    }

    public bool RecordLiveTick(FrametimeSnapshot ft, long availableRamMB, double timerResMs)
    {
        lock (_sync)
        {
            if (!_isRecording) return false;
            if (!ft.IsLive || !ft.IsGame3D || ft.AverageFps < 10.0) return false;

            if (string.IsNullOrEmpty(_detectedGameName) && !string.IsNullOrWhiteSpace(ft.ActiveProcessName))
            {
                _detectedGameName = ft.ActiveProcessName;
            }
            else if (!string.IsNullOrEmpty(_detectedGameName) &&
                     !string.IsNullOrWhiteSpace(ft.ActiveProcessName) &&
                     !_detectedGameName.Equals(ft.ActiveProcessName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            _avgFps.Add(ft.AverageFps);
            if (ft.OnePercentLowFps > 1.0) _low1.Add(ft.OnePercentLowFps);
            if (ft.ZeroPointOnePercentLowFps > 1.0) _low01.Add(ft.ZeroPointOnePercentLowFps);
            if (ft.P99FrametimeMs > 0.1) _p99Ft.Add(ft.P99FrametimeMs);
            _stutter.Add(ft.StutterPercent);
            if (availableRamMB > 0) _availRam.Add(availableRamMB);
            if (timerResMs > 0) _timerMs.Add(timerResMs);

            return _avgFps.Count >= _targetDurationSec;
        }
    }

    public InGameAbSession? StopAndSaveRecording()
    {
        lock (_sync)
        {
            if (!_isRecording) return null;
            _isRecording = false;
            if (_avgFps.Count < 3) return null;

            double avgFps = _avgFps.Average();
            double low1 = _low1.Count > 0 ? _low1.Average() : avgFps;
            double low01 = _low01.Count > 0 ? _low01.Average() : low1;
            double p99 = _p99Ft.Count > 0 ? _p99Ft.Average() : (1000.0 / Math.Max(1.0, low1));
            double stutter = _stutter.Count > 0 ? _stutter.Average() : 0;

            var session = new InGameAbSession
            {
                Slot = _activeSlot,
                CapturedAtUtc = DateTime.UtcNow,
                GameProcessName = string.IsNullOrWhiteSpace(_detectedGameName) ? "3D Game" : _detectedGameName,
                ProfileSummary = _activeProfileSummary,
                DurationSeconds = Math.Max(_avgFps.Count, (int)Math.Round((DateTime.UtcNow - _recordingStartUtc).TotalSeconds)),
                SampleCount = _avgFps.Count,
                AverageFps = Math.Round(avgFps, 1),
                OnePercentLowFps = Math.Round(low1, 1),
                ZeroPointOnePercentLowFps = Math.Round(low01, 1),
                P99FrametimeMs = Math.Round(p99, 1),
                StutterPercent = Math.Round(stutter, 1),
                AvgAvailableRamMB = _availRam.Count > 0 ? (long)Math.Round(_availRam.Average()) : 0,
                AvgTimerResolutionMs = _timerMs.Count > 0 ? Math.Round(_timerMs.Average(), 2) : 0
            };

            var storage = LoadStorage();
            if (_activeSlot == "B")
            {
                storage.SessionB = session;
            }
            else
            {
                storage.SessionA = session;
                storage.SessionB = null;
            }
            SaveStorage(storage);
            return session;
        }
    }

    public void CancelRecording()
    {
        lock (_sync) { _isRecording = false; ClearBuffersLocked(); }
    }

    public void ClearSavedSessions()
    {
        lock (_sync)
        {
            _isRecording = false;
            ClearBuffersLocked();
            try { if (File.Exists(_storagePath)) File.Delete(_storagePath); } catch { }
        }
    }

    public InGameAbStorage LoadStorage()
    {
        try
        {
            if (File.Exists(_storagePath))
                return JsonHelper.Read<InGameAbStorage>(File.ReadAllText(_storagePath, Encoding.UTF8)) ?? new InGameAbStorage();
        }
        catch { }
        return new InGameAbStorage();
    }

    public void SaveStorage(InGameAbStorage storage)
    {
        try { JsonHelper.WriteFileAtomic(_storagePath, JsonHelper.Write(storage)); } catch { }
    }

    public InGameAbCompareReport GetCurrentReport()
    {
        var st = LoadStorage();
        return ComputeComparison(st.SessionA, st.SessionB);
    }

    public static InGameAbCompareReport ComputeComparison(InGameAbSession? a, InGameAbSession? b)
    {
        static string FormatSession(InGameAbSession s, string tag) =>
            $"{tag} [{s.GameProcessName} • {s.SampleCount}s • {s.ProfileSummary}]: Avg {s.AverageFps:F1} FPS • 1%L {s.OnePercentLowFps:F1} • 0.1%L {s.ZeroPointOnePercentLowFps:F1} • P99 {s.P99FrametimeMs:F1}ms • Stutter {s.StutterPercent:F1}%";

        if (a == null)
        {
            return new InGameAbCompareReport
            {
                HasSessionA = false,
                HasSessionB = b != null,
                VerdictBadge = "PASSO 1: REGISTRA A",
                VerdictColorHex = "#37D6E8",
                Headline = "Avvia un gioco reale e registra Sessione A (senza boost) come riferimento.",
                SessionBSummary = b != null ? FormatSession(b, "Sessione B") : "Sessione B: non ancora registrata."
            };
        }

        if (b == null)
        {
            return new InGameAbCompareReport
            {
                HasSessionA = true,
                HasSessionB = false,
                VerdictBadge = "PASSO 2: REGISTRA B",
                VerdictColorHex = "#FFB020",
                Headline = $"Sessione A registrata su '{a.GameProcessName}' ({a.AverageFps:F1} Avg / {a.OnePercentLowFps:F1} 1%L). Attiva HypeBoost e registra Sessione B!",
                SessionASummary = FormatSession(a, "Sessione A"),
                SessionBSummary = "Sessione B: in attesa di registrazione..."
            };
        }

        double avgDeltaPct = ((b.AverageFps - a.AverageFps) / Math.Max(1.0, a.AverageFps)) * 100.0;
        double low1DeltaPct = ((b.OnePercentLowFps - a.OnePercentLowFps) / Math.Max(1.0, a.OnePercentLowFps)) * 100.0;
        double low01DeltaPct = ((b.ZeroPointOnePercentLowFps - a.ZeroPointOnePercentLowFps) / Math.Max(1.0, a.ZeroPointOnePercentLowFps)) * 100.0;
        double p99DeltaMs = b.P99FrametimeMs - a.P99FrametimeMs;
        double stutterDelta = b.StutterPercent - a.StutterPercent;
        double compositePct = (avgDeltaPct * 0.45) + (low1DeltaPct * 0.40) + (low01DeltaPct * 0.15);

        bool gameMismatch = !string.IsNullOrWhiteSpace(a.GameProcessName) &&
                            !string.IsNullOrWhiteSpace(b.GameProcessName) &&
                            !a.GameProcessName.Equals(b.GameProcessName, StringComparison.OrdinalIgnoreCase);
        bool insufficientSamples = a.SampleCount < 5 || b.SampleCount < 5;
        bool lowsRegressed = low1DeltaPct <= -3.0 || low01DeltaPct <= -5.0 || (low1DeltaPct <= -2.0 && low01DeltaPct <= -2.0);

        string badge, color, headline;
        if (gameMismatch)
        {
            badge = "INCONCLUDENTE (GIOCHI DIVERSI)";
            color = "#FFB020";
            headline = $"Sessione A ('{a.GameProcessName}') e Sessione B ('{b.GameProcessName}') sono giochi diversi: registra entrambe nello stesso gioco.";
        }
        else if (insufficientSamples)
        {
            badge = "INCONCLUDENTE (POCHI CAMPIONI)";
            color = "#FFB020";
            headline = $"Campioni insufficienti (A={a.SampleCount}, B={b.SampleCount}; minimo 5). Registra sessioni piu' lunghe.";
        }
        else if (lowsRegressed)
        {
            badge = "REGRESSIONE MINIMI (1% / 0.1%)";
            color = "#FF4D5E";
            headline = $"I minimi di fluidita' sono peggiorati (1%L {low1DeltaPct:+0.0;-0.0;0.0}%, 0.1%L {low01DeltaPct:+0.0;-0.0;0.0}%) nonostante Avg FPS {avgDeltaPct:+0.0;-0.0;0.0}%.";
        }
        else if (compositePct >= 1.5)
        {
            badge = "MIGLIORAMENTO VERIFICATO";
            color = "#3DDC97";
            headline = $"HypeBoost migliora +{avgDeltaPct:0.0}% Avg FPS e {low1DeltaPct:+0.0;-0.0;0.0}% su 1% Low (P99 {p99DeltaMs:+0.0;-0.0;0.0} ms).";
        }
        else if (compositePct <= -1.5)
        {
            badge = "REGRESSIONE";
            color = "#FF4D5E";
            headline = $"Sessione B perde {avgDeltaPct:F1}% Avg FPS / {low1DeltaPct:F1}% su 1% Low rispetto ad A.";
        }
        else
        {
            badge = "PARITA'";
            color = "#37D6E8";
            headline = $"Prestazioni entro il margine di errore ({avgDeltaPct:+0.0;-0.0;0.0}% Avg, {low1DeltaPct:+0.0;-0.0;0.0}% 1% Low).";
        }

        var inv = CultureInfo.InvariantCulture;
        string deltaLine =
            $"Avg FPS {avgDeltaPct.ToString("+0.0;-0.0;0.0", inv)}%  •  1% Low {low1DeltaPct.ToString("+0.0;-0.0;0.0", inv)}%  •  0.1% Low {low01DeltaPct.ToString("+0.0;-0.0;0.0", inv)}%  •  P99 {p99DeltaMs.ToString("+0.0;-0.0;0.0", inv)}ms  •  Stutter {stutterDelta.ToString("+0.0;-0.0;0.0", inv)}%";

        var md = new StringBuilder();
        md.AppendLine("# HypeBoost — Confronto In-Game A/B Reale (ETW)");
        md.AppendLine($"- **Verdetto:** {badge} — {headline}");
        md.AppendLine($"- **Sessione A:** `{a.GameProcessName}` ({a.SampleCount}s) — {a.ProfileSummary}");
        md.AppendLine($"- **Sessione B:** `{b.GameProcessName}` ({b.SampleCount}s) — {b.ProfileSummary}");
        md.AppendLine();
        md.AppendLine("| Metrica | Sessione A | Sessione B | Delta |");
        md.AppendLine("|---|---:|---:|---:|");
        md.AppendLine($"| Avg FPS | {a.AverageFps.ToString("F1", inv)} | {b.AverageFps.ToString("F1", inv)} | {avgDeltaPct.ToString("+0.0;-0.0;0.0", inv)}% |");
        md.AppendLine($"| 1% Low FPS | {a.OnePercentLowFps.ToString("F1", inv)} | {b.OnePercentLowFps.ToString("F1", inv)} | {low1DeltaPct.ToString("+0.0;-0.0;0.0", inv)}% |");
        md.AppendLine($"| 0.1% Low FPS | {a.ZeroPointOnePercentLowFps.ToString("F1", inv)} | {b.ZeroPointOnePercentLowFps.ToString("F1", inv)} | {low01DeltaPct.ToString("+0.0;-0.0;0.0", inv)}% |");
        md.AppendLine($"| Frametime P99 | {a.P99FrametimeMs.ToString("F1", inv)} ms | {b.P99FrametimeMs.ToString("F1", inv)} ms | {p99DeltaMs.ToString("+0.0;-0.0;0.0", inv)} ms |");
        md.AppendLine($"| Stutter % | {a.StutterPercent.ToString("F1", inv)}% | {b.StutterPercent.ToString("F1", inv)}% | {stutterDelta.ToString("+0.0;-0.0;0.0", inv)}% |");
        md.AppendLine($"| RAM disp. media | {a.AvgAvailableRamMB} MB | {b.AvgAvailableRamMB} MB | {(b.AvgAvailableRamMB - a.AvgAvailableRamMB):+#;-#;0} MB |");
        md.AppendLine($"| Timer OS medio | {a.AvgTimerResolutionMs.ToString("F2", inv)} ms | {b.AvgTimerResolutionMs.ToString("F2", inv)} ms | {(b.AvgTimerResolutionMs - a.AvgTimerResolutionMs).ToString("+0.00;-0.00;0.00", inv)} ms |");

        return new InGameAbCompareReport
        {
            HasSessionA = true,
            HasSessionB = true,
            VerdictBadge = badge,
            VerdictColorHex = color,
            Headline = headline,
            SessionASummary = FormatSession(a, "Sessione A"),
            SessionBSummary = FormatSession(b, "Sessione B"),
            DeltaSummaryLine = deltaLine,
            AvgFpsDeltaPct = Math.Round(avgDeltaPct, 1),
            OnePctLowDeltaPct = Math.Round(low1DeltaPct, 1),
            ZeroPointOneLowDeltaPct = Math.Round(low01DeltaPct, 1),
            P99FrametimeDeltaMs = Math.Round(p99DeltaMs, 1),
            StutterDeltaPct = Math.Round(stutterDelta, 1),
            MarkdownReport = md.ToString()
        };
    }

    private void ClearBuffersLocked()
    {
        _avgFps.Clear();
        _low1.Clear();
        _low01.Clear();
        _p99Ft.Clear();
        _stutter.Clear();
        _availRam.Clear();
        _timerMs.Clear();
    }
}
