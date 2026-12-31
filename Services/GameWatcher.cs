using System.Diagnostics;
using System.Windows.Threading;

namespace HypeBoost;

public sealed class GameWatcher : IDisposable
{
    private readonly DispatcherTimer _timer;
    private readonly Func<List<string>> _getWatchedGames;
    private string? _activeGame;
    private bool _enabled;

    public event Action<string>? GameStarted;
    public event Action<string>? GameExited;

    public string? ActiveGame => _activeGame;

    public GameWatcher(Func<List<string>> getWatchedGames)
    {
        _getWatchedGames = getWatchedGames;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _timer.Tick += OnTick;
    }

    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        if (enabled)
        {
            if (!_timer.IsEnabled) _timer.Start();
        }
        else
        {
            _timer.Stop();
            _activeGame = null;
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!_enabled) return;
        var games = _getWatchedGames();
        if (games == null || games.Count == 0)
        {
            if (_activeGame != null)
            {
                string prev = _activeGame;
                _activeGame = null;
                GameExited?.Invoke(prev);
            }
            return;
        }

        var watched = new HashSet<string>(
            games.Select(Engine.Norm).Where(x => x.Length > 0),
            StringComparer.OrdinalIgnoreCase);

        string? foundRunning = null;
        Process[] procs = Array.Empty<Process>();
        try
        {
            procs = Process.GetProcesses();
            foreach (var p in procs)
            {
                try
                {
                    if (watched.Contains(Engine.Norm(p.ProcessName)))
                    {
                        foundRunning = p.ProcessName;
                        break;
                    }
                }
                catch { }
            }
        }
        catch { }
        finally
        {
            foreach (var p in procs) { try { p.Dispose(); } catch { } }
        }

        if (foundRunning != null && _activeGame == null)
        {
            _activeGame = foundRunning;
            GameStarted?.Invoke(foundRunning);
        }
        else if (foundRunning == null && _activeGame != null)
        {
            string prev = _activeGame;
            _activeGame = null;
            GameExited?.Invoke(prev);
        }
    }

    public void Dispose() => _timer.Stop();
}
