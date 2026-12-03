using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;

namespace GanlanSetup
{
    /// <summary>
    /// Entry point. The exe carries an APP section (config + UI) and, for an installer, a PAYLOAD section;
    /// without a payload it is the uninstaller. Exit codes: docs/format.md, section 3.
    /// </summary>
    static class Program
    {
        public const int ExitOk = 0, ExitFailed = 1, ExitCorrupt = 2, ExitCancelled = 3, ExitNotInstalled = 4, ExitBadArgs = 5, ExitNoBundle = 6;

        public static Options Opt;
        public static string SelfPath;
        public static Bundle Bundle;
        static AppConfig C => Bundle.Config;
        static readonly List<string> DeleteAfterExit = new List<string>();
        static bool _uninstallMode;

        /// <summary>
        /// Files the uninstaller may leave for a moment: the original Uninstall.exe while its process waits for us (/S).
        /// They are deleted by a delayed cmd after we exit.
        /// </summary>
        public static readonly List<string> Deferred = new List<string>();
        static string _originalUninstaller;
        public static bool DeferUninstaller(string path) =>
            _originalUninstaller != null && string.Equals(path, _originalUninstaller, StringComparison.OrdinalIgnoreCase);

        [STAThread]
        static int Main(string[] args)
        {
            Opt = Options.Parse(args);
            SelfPath = Assembly.GetExecutingAssembly().Location;
            try
            {
                try
                {
                    Bundle = Bundle.Open(SelfPath);
                }
                catch (CorruptPackageException e)
                {
                    if (!Opt.Silent) MessageBox.Show(e.Message, "Setup", MessageBoxButton.OK, MessageBoxImage.Error);
                    return ExitCorrupt;
                }
                if (Bundle == null)
                {
                    if (!Opt.Silent) MessageBox.Show(Strings.T("dlg.noBundle"), "GanlanSetup", MessageBoxButton.OK, MessageBoxImage.Information);
                    return ExitNoBundle;
                }
                Strings.Init(Bundle.StringsJson, C, Opt.Lang);
                Env.Init(C);
                _uninstallMode = Bundle.Payload == null;
                if (Opt.Error != null)
                {
                    if (!Opt.Silent) Message(Strings.T("dlg.badArgs", "error", Opt.Error), MessageBoxImage.Warning);
                    return ExitBadArgs;
                }
                return _uninstallMode ? Uninstall() : Install();
            }
            finally
            {
                CleanupAfterExit();
            }
        }

        // ---------------- install ----------------

        static int Install()
        {
            if (Opt.Dir != null && SetupController.ValidateDir(Opt.Dir, out _) != null)
            {
                if (!Opt.Silent) Message(Strings.T("err.badDir", "dir", Opt.Dir), MessageBoxImage.Warning);
                return ExitBadArgs;
            }
            if (NeedElevation()) return RelaunchElevated();
            if (Opt.Silent) return SilentInstall(false);
            return RunWindow(new SetupController(Bundle, null), () =>
            {
                var choice = MessageBox.Show(Strings.T("dlg.noWebView2"), Strings.T("title.setup"),
                    MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
                if (choice == MessageBoxResult.Yes) Shell.OpenUrl("https://developer.microsoft.com/microsoft-edge/webview2/");
                return choice == MessageBoxResult.No ? SilentInstall(true) : ExitCancelled;
            });
        }

        public static string DefaultDir()
        {
            if (Opt.Dir != null)
            {
                try { return Paths.Normalize(Opt.Dir); }
                catch (Exception) { }
            }
            return Env.Current.InstalledDir() ?? Env.Current.DefaultInstallDir;
        }

        /// <summary>Shortcut defaults: from the config on a fresh install; on an update, whatever exists now. --no-* always wins.</summary>
        public static void ShortcutDefaults(string dir, out bool desktop, out bool startMenu)
        {
            Env env = Env.Current;
            string installed = env.InstalledDir();
            bool upgrade = installed != null && Paths.Same(installed, dir);
            desktop = C.OfferDesktop && !Opt.NoDesktop && (upgrade ? File.Exists(env.DesktopLink) : C.Desktop);
            startMenu = C.OfferStartMenu && !Opt.NoStartMenu && (upgrade ? File.Exists(env.MenuLink) : C.StartMenu);
        }

        static int SilentInstall(bool showResult)
        {
            string dir = DefaultDir();
            ShortcutDefaults(dir, out bool desktop, out bool startMenu);
            using (var reporter = new Reporter("Setup"))
            {
                try
                {
                    new InstallEngine(Bundle, reporter).Run(dir, desktop, startMenu);
                    if (showResult) Message(Strings.T("dlg.installed", "dir", dir), MessageBoxImage.Information);
                    return ExitOk;
                }
                catch (Exception e)
                {
                    reporter.Log(Strings.T("log.failed", "error", Shell.Describe(e)));
                    if (!(e is SetupException) && !(e is CorruptPackageException)) reporter.Log(e.ToString());
                    if (showResult) Message(Strings.T("dlg.failed", "error", Shell.Describe(e), "log", reporter.LogPath), MessageBoxImage.Error);
                    return Shell.ExitCodeFor(e);
                }
            }
        }

        // ---------------- uninstall ----------------

        static int Uninstall()
        {
            string dir = Opt.Dir;
            if (dir == null)
            {
                string here = Path.GetDirectoryName(SelfPath);
                dir = File.Exists(Path.Combine(here, C.Exe)) || File.Exists(Path.Combine(here, AppConfig.ManifestName))
                    ? here
                    : Env.Current.InstalledDir();
            }
            if (dir == null || !Directory.Exists(dir))
            {
                if (!Opt.Silent) Message(Strings.T("dlg.notInstalled"), MessageBoxImage.Warning);
                return ExitNotInstalled;
            }
            Opt.Dir = dir = Paths.Normalize(dir);
            // never keep the install folder as current directory (double-click in Explorer, or started by the app):
            // the temp copy and the elevated copy would inherit it and the folder itself could not be removed
            Directory.SetCurrentDirectory(Path.GetTempPath());

            if (!Opt.FromTemp)
            {
                // run a copy from %TEMP%, so the install folder (Uninstall.exe included) can be deleted
                string temp = Path.Combine(Path.GetTempPath(), C.Id + "-Uninstall-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".exe");
                File.Copy(SelfPath, temp);
                using (Process child = Process.Start(new ProcessStartInfo(temp, Opt.CommandLine("--from-temp"))
                {
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetTempPath(),
                }))
                {
                    if (!Opt.Silent) return ExitOk;
                    // silent: wait, so scripts get the real result; the copy deletes this exe after we are gone
                    child.WaitForExit();
                    return child.ExitCode;
                }
            }

            DeleteAfterExit.Add(SelfPath);
            _originalUninstaller = Path.Combine(dir, AppConfig.UninstallerName);
            if (NeedElevation()) return RelaunchElevated();
            if (Opt.Silent) return SilentUninstall(dir, Opt.RemoveData, false);
            return RunWindow(new SetupController(Bundle, dir), () =>
            {
                var choice = MessageBox.Show(Strings.T("dlg.noWebView2Uninstall"), Strings.T("title.uninstall"),
                    MessageBoxButton.YesNo, MessageBoxImage.Warning);
                return choice == MessageBoxResult.Yes ? SilentUninstall(dir, false, true) : ExitCancelled;
            });
        }

        static int SilentUninstall(string dir, bool removeData, bool showResult)
        {
            using (var reporter = new Reporter("Uninstall"))
            {
                try
                {
                    new UninstallEngine(C, reporter, DeferUninstaller, Deferred).Run(dir, removeData);
                    if (showResult) Message(Strings.T("dlg.uninstalled"), MessageBoxImage.Information);
                    return ExitOk;
                }
                catch (Exception e)
                {
                    reporter.Log(Strings.T("log.failed", "error", Shell.Describe(e)));
                    if (!(e is SetupException)) reporter.Log(e.ToString());
                    if (showResult) Message(Strings.T("dlg.failed", "error", Shell.Describe(e), "log", reporter.LogPath), MessageBoxImage.Error);
                    return Shell.ExitCodeFor(e);
                }
            }
        }

        // ---------------- elevation ----------------

        /// <summary>machine scope writes Program Files / HKLM: needs admin. user scope and the sandbox never elevate.</summary>
        static bool NeedElevation() => C.Machine && !Env.Current.Sandbox && !Env.IsAdmin();

        static int RelaunchElevated()
        {
            if (!Opt.Elevated)
            {
                try
                {
                    using (Process p = Process.Start(new ProcessStartInfo(SelfPath, Opt.FromTemp ? Opt.CommandLine("--elevated", "--from-temp") : Opt.CommandLine("--elevated"))
                    {
                        UseShellExecute = true,
                        Verb = "runas",
                        WorkingDirectory = Path.GetTempPath(),
                    }))
                    {
                        // wait: silent callers get the result; the temp uninstaller can only be deleted after it ends
                        p.WaitForExit();
                        return p.ExitCode;
                    }
                }
                catch (Win32Exception)
                {
                    // "No" in the UAC prompt
                    return ExitCancelled;
                }
            }
            if (!Opt.Silent) Message(Strings.T("dlg.needAdmin"), MessageBoxImage.Warning);
            return ExitFailed;
        }

        // ---------------- window ----------------

        static int RunWindow(SetupController controller, Func<int> noWebView)
        {
            string temp = Path.Combine(Path.GetTempPath(), "GanlanSetup-" + Process.GetCurrentProcess().Id);
            DeleteAfterExit.Add(temp);
            WebViewLoader.Extract(temp);
            if (!WebViewLoader.RuntimeAvailable()) return Env.Current.CapturePath != null ? ExitFailed : noWebView();
            return RunApp(controller, Path.Combine(temp, "WebView2"));
        }

        // everything touching WebView2 types lives in its own method: JIT only after the DLLs are extracted
        [MethodImpl(MethodImplOptions.NoInlining)]
        static int RunApp(SetupController controller, string userDataFolder)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            var window = new HostWindow(controller, Bundle, userDataFolder, Opt.DevTools);
            app.Run(window);
            return controller.ExitCode;
        }

        public static void Message(string text, MessageBoxImage icon)
        {
            string title = Strings.T(_uninstallMode ? "title.uninstall" : "title.setup");
            MessageBox.Show(text, title, MessageBoxButton.OK, icon);
        }

        /// <summary>
        /// After exit: the WebView2 data folder (its processes need a moment to end), the temp copy of the uninstaller,
        /// and deferred files (the original Uninstall.exe of a waiting parent, then its folder if empty).
        /// </summary>
        static void CleanupAfterExit()
        {
            var left = new List<string>();
            foreach (string path in DeleteAfterExit.Where(p => !string.Equals(p, SelfPath, StringComparison.OrdinalIgnoreCase)))
            {
                bool gone = false;
                for (int i = 0; i < 15 && !gone; i++)
                {
                    try
                    {
                        if (Directory.Exists(path)) Directory.Delete(path, true);
                        gone = true;
                    }
                    catch (Exception)
                    {
                        Thread.Sleep(200);
                    }
                }
                if (!gone) left.Add(path);
            }
            bool deleteSelf = DeleteAfterExit.Any(p => string.Equals(p, SelfPath, StringComparison.OrdinalIgnoreCase));
            var deferred = Deferred.Where(File.Exists).ToList();
            if (left.Count == 0 && !deleteSelf && deferred.Count == 0) return;

            var commands = new List<string> { "ping 127.0.0.1 -n 3 >nul" };
            foreach (string file in deferred)
            {
                // try twice: the waiting parent exits right after us, but give it a few seconds
                commands.Add("del /f /q " + Paths.Quote(file) + " >nul 2>&1");
                // (the IF needs its own parentheses, or everything after it on the line becomes part of its body)
                commands.Add("(if exist " + Paths.Quote(file) + " (ping 127.0.0.1 -n 4 >nul & del /f /q " + Paths.Quote(file) + " >nul 2>&1))");
                // the folder goes only if nothing else is left (user data stays, and then so does the folder)
                commands.Add("rmdir " + Paths.Quote(Path.GetDirectoryName(file)) + " >nul 2>&1");
            }
            commands.AddRange(left.Select(d => "rmdir /s /q " + Paths.Quote(d) + " >nul 2>&1"));
            if (deleteSelf) commands.Add("del /f /q " + Paths.Quote(SelfPath) + " >nul 2>&1");
            try
            {
                Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c " + string.Join(" & ", commands))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetTempPath(),
                });
            }
            catch (Exception)
            {
            }
        }
    }
}
