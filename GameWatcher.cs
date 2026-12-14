using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Threading;

namespace HypeBoost
{
    public sealed class GameWatcher : IDisposable
    {
        readonly DispatcherTimer _timer;
        readonly Func<List<string>> _getWatchedGames;
        string _activeGame;
        bool _enabled;

        public event Action<string> GameStarted;
        public event Action<string> GameExited;

        public string ActiveGame { get { return _activeGame; } }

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

        void OnTick(object sender, EventArgs e)
        {
            if (!_enabled) return;
            var games = _getWatchedGames();
            if (games == null || games.Count == 0)
            {
                if (_activeGame != null)
                {
                    string prev = _activeGame;
                    _activeGame = null;
                    var exited = GameExited;
                    if (exited != null) exited(prev);
                }
                return;
            }

            var watched = new HashSet<string>(games.Select(Engine.Norm).Where(x => x.Length > 0), StringComparer.OrdinalIgnoreCase);
            string foundRunning = null;
            Process[] procs = null;
            try
            {
                procs = Process.GetProcesses();
                foreach (var p in procs)
                {
                    try
                    {
                        string norm = Engine.Norm(p.ProcessName);
                        if (watched.Contains(norm))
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
                if (procs != null)
                    foreach (var p in procs) { try { p.Dispose(); } catch { } }
            }

            if (foundRunning != null && _activeGame == null)
            {
                _activeGame = foundRunning;
                var started = GameStarted;
                if (started != null) started(foundRunning);
            }
            else if (foundRunning == null && _activeGame != null)
            {
                string prev = _activeGame;
                _activeGame = null;
                var exited = GameExited;
                if (exited != null) exited(prev);
            }
        }

        public static List<string> DiscoverInstalledGames()
        {
            var found = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "unins000", "uninstall", "vc_redist", "vcredist_x64", "vcredist_x86", "dxsetup",
                "crashreportclient", "unrealcefsubprocess", "unitycrashhandler64", "unitycrashhandler32",
                "easyanticheat_setup", "easyanticheat_eos_setup", "battleye", "beclient", "beservice",
                "redist", "dotnetfx", "ndp", "setup", "updater", "launcher", "steamservice"
            };

            // 1. Steam library folders
            try
            {
                var steamRoots = new List<string>
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Steam")
                };
                var libraryPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var root in steamRoots)
                {
                    if (!Directory.Exists(root)) continue;
                    libraryPaths.Add(root);
                    string vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
                    if (File.Exists(vdf))
                    {
                        string content = File.ReadAllText(vdf);
                        foreach (Match m in Regex.Matches(content, "\"path\"\\s+\"([^\"]+)\""))
                        {
                            string p = m.Groups[1].Value.Replace(@"\\", @"\");
                            if (Directory.Exists(p)) libraryPaths.Add(p);
                        }
                    }
                }

                foreach (var lib in libraryPaths)
                {
                    string common = Path.Combine(lib, "steamapps", "common");
                    if (!Directory.Exists(common)) continue;
                    foreach (var gameDir in Directory.GetDirectories(common))
                    {
                        string dirName = Path.GetFileName(gameDir);
                        if (dirName.IndexOf("Steamworks", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        AddCandidateExes(gameDir, found, ignored, 1);
                    }
                }
            }
            catch { }

            // 2. Epic Games Manifests
            try
            {
                string manifests = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "Epic", "EpicGamesLauncher", "Data", "Manifests");
                if (Directory.Exists(manifests))
                {
                    foreach (var file in Directory.GetFiles(manifests, "*.item"))
                    {
                        string txt = File.ReadAllText(file);
                        var mLoc = Regex.Match(txt, "\"InstallLocation\"\\s*:\\s*\"([^\"]+)\"");
                        var mExe = Regex.Match(txt, "\"LaunchExecutable\"\\s*:\\s*\"([^\"]+)\"");
                        if (mExe.Success)
                        {
                            string exeName = Path.GetFileNameWithoutExtension(mExe.Groups[1].Value.Replace(@"\\", @"\"));
                            if (!string.IsNullOrWhiteSpace(exeName) && !ignored.Contains(exeName))
                                found.Add(exeName);
                        }
                        else if (mLoc.Success)
                        {
                            string dir = mLoc.Groups[1].Value.Replace(@"\\", @"\");
                            if (Directory.Exists(dir)) AddCandidateExes(dir, found, ignored, 1);
                        }
                    }
                }
            }
            catch { }

            return found.ToList();
        }

        static void AddCandidateExes(string dir, ISet<string> found, HashSet<string> ignored, int maxDepth)
        {
            try
            {
                foreach (var exe in Directory.GetFiles(dir, "*.exe"))
                {
                    string name = Path.GetFileNameWithoutExtension(exe);
                    if (string.IsNullOrWhiteSpace(name) || ignored.Contains(name)) continue;
                    if (name.IndexOf("crash", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("unins", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("redist", StringComparison.OrdinalIgnoreCase) >= 0)
                        continue;
                    found.Add(name);
                }
                if (maxDepth > 0)
                {
                    foreach (var sub in Directory.GetDirectories(dir))
                    {
                        string subName = Path.GetFileName(sub);
                        if (subName.Equals("Engine", StringComparison.OrdinalIgnoreCase) ||
                            subName.Equals("Redist", StringComparison.OrdinalIgnoreCase) ||
                            subName.Equals("_CommonRedist", StringComparison.OrdinalIgnoreCase))
                            continue;
                        AddCandidateExes(sub, found, ignored, maxDepth - 1);
                    }
                }
            }
            catch { }
        }

        public void Dispose()
        {
            _timer.Stop();
        }
    }
}
