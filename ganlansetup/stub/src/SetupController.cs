using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace GanlanSetup
{
    /// <summary>What the controller needs from the window (not HostWindow itself: its WebView2 DLLs load only after extraction).</summary>
    interface IHost
    {
        Dispatcher Dispatcher { get; }
        IntPtr Handle { get; }
        /// <summary>The WebView2 runtime supports app-region: drag (otherwise the page sends "drag").</summary>
        bool NativeDrag { get; }
        void Send(object message);
        void DragMoveFromPage();
        void Close();
    }

    /// <summary>
    /// Between the page and install / uninstall (docs/format.md, section 5).
    /// Page → here: ready, browse, checkDir, install, uninstall, launch, openFolder, openLog, copy, openUrl, drag, minimize, close.
    /// Here → page: init, dir, progress, log, done, closeRequest.
    /// </summary>
    sealed class SetupController
    {
        readonly Bundle _bundle;
        readonly AppConfig _c;
        readonly string _uninstallDir;
        public bool IsUninstall => _bundle.Payload == null;
        public IHost Host;
        /// <summary>3 = closed before finishing; 0 after a successful run; 1 / 2 after a failed one.</summary>
        public int ExitCode = 3;

        bool _busy, _finished, _closeConfirmed, _pageReady;
        string _installedDir, _lastDir, _logPath;
        readonly object _lock = new object();
        readonly List<string> _pendingLogs = new List<string>();
        Dictionary<string, object> _pendingProgress;
        DispatcherTimer _flushTimer;

        public SetupController(Bundle bundle, string uninstallDir)
        {
            _bundle = bundle;
            _c = bundle.Config;
            _uninstallDir = uninstallDir;
        }

        public object Window
        {
            set => Host = (IHost)value;
        }

        /// <summary>Never while working; before finishing the page asks first.</summary>
        public bool CanClose => !_busy && (_closeConfirmed || _finished || !_pageReady);

        public void RequestClose()
        {
            if (_busy) return;
            Host.Send(new Dictionary<string, object> { ["type"] = "closeRequest" });
        }

        public void ForceClose()
        {
            _closeConfirmed = true;
            Host.Close();
        }

        static string Str(Dictionary<string, object> m, string key) => m.TryGetValue(key, out object v) ? v as string : null;
        static bool Bool(Dictionary<string, object> m, string key) => m.TryGetValue(key, out object v) && v is bool b && b;

        public void OnMessage(Dictionary<string, object> m)
        {
            switch (Str(m, "type"))
            {
                case "ready":
                    _pageReady = true;
                    Host.Send(InitState());
                    break;
                case "browse":
                    if (!IsUninstall && _c.AllowChangeDir) Browse(Str(m, "dir"));
                    break;
                case "checkDir":
                    Host.Send(DirState(Str(m, "dir"), false));
                    break;
                case "install":
                    StartInstall(Str(m, "dir"), Bool(m, "desktop") && _c.OfferDesktop, Bool(m, "startMenu") && _c.OfferStartMenu);
                    break;
                case "uninstall":
                    StartUninstall(Bool(m, "removeData"));
                    break;
                case "launch":
                    if (_finished && !IsUninstall && _lastDir != null && _c.FinishLaunch && !Env.Current.Sandbox)
                        Shell.Launch(Path.Combine(_lastDir, _c.Exe), _c.LaunchArgs);
                    break;
                case "openFolder":
                    Shell.OpenFolder(Str(m, "dir") ?? _lastDir);
                    break;
                case "openLog":
                    Shell.OpenFile(_logPath);
                    break;
                case "copy":
                    try { Clipboard.SetText(Str(m, "text") ?? ""); }
                    catch (Exception) { }
                    break;
                case "openUrl":
                    Shell.OpenUrl(Str(m, "url"));
                    break;
                case "drag":
                    Host.DragMoveFromPage();
                    break;
                case "minimize":
                    if (Host is Window w) w.WindowState = WindowState.Minimized;
                    break;
                case "close":
                    if (!_busy) ForceClose();
                    break;
            }
        }

        Dictionary<string, object> InitState()
        {
            Env env = Env.Current;
            var state = new Dictionary<string, object>
            {
                ["type"] = "init",
                ["mode"] = IsUninstall ? "uninstall" : "install",
                ["lang"] = Strings.Lang,
                ["strings"] = Strings.PageTable(),
                ["app"] = new Dictionary<string, object>
                {
                    ["id"] = _c.Id,
                    ["name"] = Strings.AppName,
                    ["version"] = _c.Version,
                    ["publisher"] = _c.Publisher,
                    ["homepage"] = _c.Homepage,
                },
                ["ui"] = _c.Ui,
                ["finish"] = _c.Finish,
                ["sandbox"] = env.Sandbox,
                ["sandboxDir"] = env.SandboxRoot,
                ["nativeDrag"] = Host.NativeDrag,
                ["frame"] = Native.IsWindows11 ? "system" : "region",   // Windows 10: the page draws the rounded border
            };
            string installedVersion = env.InstalledVersion();
            _installedDir = env.InstalledDir();
            state["installedVersion"] = installedVersion;
            state["installedDir"] = _installedDir;

            if (IsUninstall)
            {
                state["version"] = installedVersion ?? _c.Version;
                state["dir"] = _uninstallDir;
                state["running"] = RunningApps.AnyUnder(_uninstallDir);
                state["keep"] = _c.UserData
                    .Where(u => File.Exists(Path.Combine(_uninstallDir, u.Path)) || Directory.Exists(Path.Combine(_uninstallDir, u.Path)))
                    .Select(u => u.Label(Strings.Lang))
                    .ToList();
                return state;
            }

            string dir = Program.DefaultDir();
            Program.ShortcutDefaults(dir, out bool desktop, out bool startMenu);
            bool upgrade = _installedDir != null && Paths.Same(_installedDir, dir);
            state["version"] = _c.Version;
            state["upgrade"] = upgrade;
            state["dirLocked"] = (upgrade && Program.Opt.Dir == null) || !_c.AllowChangeDir;
            state["allowChangeDir"] = _c.AllowChangeDir;
            state["newer"] = upgrade && IsNewer(installedVersion, _c.Version);
            state["running"] = RunningApps.AnyUnder(dir);
            state["desktop"] = desktop;
            state["startMenu"] = startMenu;
            state["offerDesktop"] = _c.OfferDesktop;
            state["offerStartMenu"] = _c.OfferStartMenu;
            foreach (var kv in DirState(dir, false)) if (kv.Key != "type") state[kv.Key] = kv.Value;
            return state;
        }

        static bool IsNewer(string installed, string package) =>
            Version.TryParse(installed ?? "", out Version a) && Version.TryParse(package ?? "", out Version b) && a > b;

        /// <summary>Checks a location; picked = just chosen in the folder dialog: a non-empty ordinary folder gets dirName appended.</summary>
        Dictionary<string, object> DirState(string raw, bool picked)
        {
            var result = new Dictionary<string, object>
            {
                ["type"] = "dir",
                ["dir"] = raw ?? "",
                ["requiredBytes"] = _bundle.Payload?.TotalSize ?? 0,
                ["freeBytes"] = -1L,
                ["dirError"] = null,
            };
            string error = ValidateDir(raw, out string dir);
            if (error == null && picked && Directory.Exists(dir)
                && !File.Exists(Path.Combine(dir, _c.Exe))
                && !string.Equals(Path.GetFileName(dir), _c.DirName, StringComparison.OrdinalIgnoreCase)
                && Directory.EnumerateFileSystemEntries(dir).Any())
            {
                dir = Path.Combine(dir, _c.DirName);
            }
            if (error == null) result["dir"] = dir;
            result["dirError"] = error;
            try
            {
                if (error == null) result["freeBytes"] = new DriveInfo(Path.GetPathRoot(dir)).AvailableFreeSpace;
            }
            catch (Exception)
            {
                // network paths and the like: free space unknown
            }
            result["existing"] = error == null && File.Exists(Path.Combine(dir, _c.Exe));
            return result;
        }

        /// <summary>Error code for the page (it shows the text), or null when the folder can be used.</summary>
        public static string ValidateDir(string raw, out string dir)
        {
            dir = null;
            if (string.IsNullOrWhiteSpace(raw)) return "empty";
            try
            {
                string trimmed = raw.Trim().Trim('"');
                if (!Path.IsPathRooted(trimmed) || trimmed.StartsWith("\\") && !trimmed.StartsWith("\\\\")) return "relative";
                dir = Paths.Normalize(trimmed);
            }
            catch (Exception)
            {
                return "invalid";
            }
            if (string.Equals(dir, Path.GetPathRoot(dir), StringComparison.OrdinalIgnoreCase)) return "root";
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (Paths.Same(dir, windows) || Paths.IsInside(dir, windows)) return "system";
            if (File.Exists(dir)) return "file";
            return null;
        }

        void Browse(string current)
        {
            string picked = Native.PickFolder(Host.Handle, null, current);
            if (picked != null) Host.Send(DirState(picked, true));
        }

        // ---------------- install / uninstall ----------------

        void StartInstall(string rawDir, bool desktop, bool startMenu)
        {
            if (_busy || IsUninstall) return;
            if (!_c.AllowChangeDir) rawDir = Program.DefaultDir();
            if (ValidateDir(rawDir, out string dir) != null)
            {
                Host.Send(new Dictionary<string, object> { ["type"] = "done", ["ok"] = false, ["exitCode"] = 5, ["error"] = Strings.T("err.badDir", "dir", rawDir) });
                return;
            }
            Run(reporter =>
            {
                _lastDir = dir;
                new InstallEngine(_bundle, reporter).Run(dir, desktop, startMenu);
                return null;
            }, "Setup");
        }

        void StartUninstall(bool removeData)
        {
            if (_busy || !IsUninstall) return;
            _lastDir = _uninstallDir;
            Run(reporter => new UninstallEngine(_c, reporter, Program.DeferUninstaller, Program.Deferred).Run(_uninstallDir, removeData), "Uninstall");
        }

        void Run(Func<Reporter, string> work, string logName)
        {
            _busy = true;
            StartFlushing();
            Task.Run(() =>
            {
                var done = new Dictionary<string, object> { ["type"] = "done" };
                int code = 0;
                using (var reporter = new Reporter(logName))
                {
                    _logPath = reporter.LogPath;
                    reporter.OnLog = line =>
                    {
                        lock (_lock) _pendingLogs.Add(line);
                    };
                    reporter.OnProgress = (phase, fraction, current, total) =>
                    {
                        lock (_lock)
                            _pendingProgress = new Dictionary<string, object>
                            {
                                ["type"] = "progress", ["phase"] = phase, ["percent"] = Math.Round(fraction * 100, 1),
                                ["done"] = current, ["total"] = total,
                            };
                    };
                    try
                    {
                        done["leftover"] = work(reporter);
                        done["ok"] = true;
                    }
                    catch (Exception e)
                    {
                        string reason = Shell.Describe(e);
                        reporter.Log(Strings.T("log.failed", "error", reason));
                        if (!(e is SetupException) && !(e is CorruptPackageException)) reporter.Log(e.ToString());
                        done["ok"] = false;
                        done["error"] = reason;
                        code = Shell.ExitCodeFor(e);
                    }
                }
                done["exitCode"] = code;
                done["logPath"] = _logPath;
                done["dir"] = _lastDir;
                Host.Dispatcher.BeginInvoke(new Action(() =>
                {
                    Flush();
                    _flushTimer?.Stop();
                    _busy = false;
                    ExitCode = code;
                    if (code == 0) _finished = true;
                    Host.Send(done);
                }));
            });
        }

        void StartFlushing()
        {
            if (_flushTimer != null)
            {
                _flushTimer.Start();
                return;
            }
            _flushTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(80), DispatcherPriority.Background, (s, e) => Flush(), Host.Dispatcher);
            _flushTimer.Start();
        }

        /// <summary>Log lines and progress are batched (hundreds of files per second while extracting).</summary>
        void Flush()
        {
            List<string> lines = null;
            Dictionary<string, object> progress;
            lock (_lock)
            {
                if (_pendingLogs.Count > 0)
                {
                    lines = new List<string>(_pendingLogs);
                    _pendingLogs.Clear();
                }
                progress = _pendingProgress;
                _pendingProgress = null;
            }
            if (lines != null) Host.Send(new Dictionary<string, object> { ["type"] = "log", ["lines"] = lines });
            if (progress != null) Host.Send(progress);
        }
    }
}
