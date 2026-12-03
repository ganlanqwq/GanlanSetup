using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Win32;

namespace GanlanSetup
{
    /// <summary>Log (also written to a file, and to --log if given) and progress of one install / uninstall run.</summary>
    sealed class Reporter : IDisposable
    {
        public readonly string LogPath;
        readonly List<StreamWriter> _files = new List<StreamWriter>();
        readonly object _lock = new object();

        public Action<string> OnLog;
        /// <summary>phase, overall fraction 0..1, current item, item count</summary>
        public Action<string, double, int, int> OnProgress;

        public Reporter(string name)
        {
            Env env = Env.Current;
            // sandbox runs log into the sandbox, so they never mix with a real install
            LogPath = Path.Combine(env.Sandbox ? env.SandboxRoot : Path.GetTempPath(), env.Config.Id + "-" + name + ".log");
            Open(LogPath);
            if (!string.IsNullOrWhiteSpace(Program.Opt.LogFile))
            {
                string extra = Path.GetFullPath(Program.Opt.LogFile);
                if (!string.Equals(extra, LogPath, StringComparison.OrdinalIgnoreCase)) Open(extra);
            }
        }

        void Open(string path)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                _files.Add(new StreamWriter(path, false, new UTF8Encoding(true)));
            }
            catch (Exception)
            {
                // no log file is no reason to stop
            }
        }

        public void Log(string line)
        {
            lock (_lock)
            {
                foreach (var f in _files)
                {
                    f.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "] " + line);
                    f.Flush();
                }
            }
            OnLog?.Invoke(line);
        }

        public void Progress(string phase, double fraction, int done = 0, int total = 0) =>
            OnProgress?.Invoke(phase, Math.Max(0, Math.Min(1, fraction)), done, total);

        public void CopyTo(string path)
        {
            lock (_lock)
            {
                if (_files.Count == 0) return;
                _files[0].Flush();
                try { File.Copy(LogPath, path, true); }
                catch (Exception) { }
            }
        }

        public void Dispose()
        {
            lock (_lock)
                foreach (var f in _files) f.Dispose();
        }
    }

    /// <summary>install-manifest.txt: the program files of the installed version (user data is never in it).</summary>
    static class Manifest
    {
        public static List<string> Read(string dir)
        {
            string path = Path.Combine(dir, AppConfig.ManifestName);
            if (!File.Exists(path)) return null;
            return File.ReadAllLines(path, Encoding.UTF8)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0 && !l.StartsWith("#"))
                .ToList();
        }

        public static void Write(string dir, AppConfig config, IEnumerable<string> files)
        {
            var lines = new List<string> { "# " + config.Name + " " + config.Version };
            lines.AddRange(files);
            File.WriteAllLines(Path.Combine(dir, AppConfig.ManifestName), lines, new UTF8Encoding(false));
        }

        /// <summary>Is this relative path (or something below it) user data?</summary>
        public static bool IsUserData(AppConfig config, string relative)
        {
            string r = relative.Replace('/', '\\').TrimStart('\\');
            return config.UserData.Any(u =>
                string.Equals(r, u.Path, StringComparison.OrdinalIgnoreCase) ||
                r.StartsWith(u.Path + "\\", StringComparison.OrdinalIgnoreCase));
        }

        public static bool IsReserved(string relative) =>
            AppConfig.Reserved.Any(n => string.Equals(relative.Replace('/', '\\').TrimStart('\\'), n, StringComparison.OrdinalIgnoreCase));
    }

    static class Shell
    {
        public static void OpenUrl(string url)
        {
            if (url == null || !(url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))) return;
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception) { }
        }

        public static void OpenFolder(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            try { Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), Paths.Quote(dir))); }
            catch (Exception) { }
        }

        public static void OpenFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
            catch (Exception) { }
        }

        /// <summary>
        /// Starts the installed app. When setup runs elevated, going through explorer.exe starts it with normal rights
        /// (arguments cannot be passed that way, so they are dropped).
        /// </summary>
        public static void Launch(string exe, string args)
        {
            try
            {
                if (Env.IsAdmin())
                    Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), Paths.Quote(exe)));
                else
                    Process.Start(new ProcessStartInfo(exe, args ?? "") { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) });
            }
            catch (Exception)
            {
            }
        }

        /// <summary>The sentence shown to the user for an error.</summary>
        public static string Describe(Exception e)
        {
            switch (e)
            {
                case SetupException _:
                case CorruptPackageException _:
                    return e.Message;
                case UnauthorizedAccessException _:
                    return Strings.T("err.access", "file", e.Message);
                case InvalidDataException _:
                    return Strings.T("err.corrupt");
                default:
                    return e.Message;
            }
        }

        /// <summary>Exit code for an exception (docs/format.md): 2 for a damaged package, 1 for everything else.</summary>
        public static int ExitCodeFor(Exception e) => e is CorruptPackageException ? 2 : 1;

        /// <summary>{installDir} {version} {previousVersion} in hook / quit command lines.</summary>
        public static string Expand(string text, string installDir, string version, string previousVersion) =>
            (text ?? "").Replace("{installDir}", installDir ?? "").Replace("{version}", version ?? "").Replace("{previousVersion}", previousVersion ?? "");

        /// <summary>A program path from the config: relative paths are relative to the install folder.</summary>
        public static string ProgramPath(string run, string installDir)
        {
            string path = Env.ExpandFolders(run.Trim().Trim('"'));
            return Path.IsPathRooted(path) ? path : Path.Combine(installDir, path);
        }
    }

    /// <summary>Runs hooks.afterInstall / hooks.beforeUninstall.</summary>
    static class Hooks
    {
        public static void Run(Hook hook, string installDir, string version, string previousVersion, Reporter r)
        {
            if (hook == null) return;
            string exe = Shell.ProgramPath(Shell.Expand(hook.Run, installDir, version, previousVersion), installDir);
            string args = Shell.Expand(hook.Args, installDir, version, previousVersion);
            if (Env.Current.Sandbox && !hook.InSandbox)
            {
                r.Log(Strings.T("log.hookSkipped", "file", exe));
                return;
            }
            r.Log(Strings.T("log.hook", "file", exe + (args.Length > 0 ? " " + args : "")));
            try
            {
                if (!File.Exists(exe)) throw new FileNotFoundException(exe);
                using (Process p = Process.Start(new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Directory.Exists(installDir) ? installDir : Path.GetTempPath(),
                }))
                {
                    if (!hook.Wait) return;
                    if (!p.WaitForExit(hook.TimeoutSeconds * 1000))
                        throw new TimeoutException(Strings.T("log.hookTimeout", "file", Path.GetFileName(exe), "seconds", hook.TimeoutSeconds));
                    r.Log(Strings.T("log.hookExit", "file", Path.GetFileName(exe), "n", p.ExitCode));
                    if (p.ExitCode != 0 && hook.Required)
                        throw new SetupException(Strings.T("err.hookFailed", "file", Path.GetFileName(exe), "error", "exit code " + p.ExitCode));
                }
            }
            catch (SetupException)
            {
                throw;
            }
            catch (Exception e)
            {
                if (hook.Required) throw new SetupException(Strings.T("err.hookFailed", "file", Path.GetFileName(exe), "error", e.Message), e);
                r.Log(Strings.T("log.hookFailed", "file", Path.GetFileName(exe), "error", e.Message));
            }
        }
    }

    /// <summary>Install: verify → close running copies → extract → stale files → folders / permissions → uninstaller → registry → shortcuts → hook.</summary>
    sealed class InstallEngine
    {
        readonly Bundle _bundle;
        readonly Payload _payload;
        readonly AppConfig _c;
        readonly Reporter _r;
        readonly Env _env = Env.Current;
        int _files;
        long _bytes;

        public InstallEngine(Bundle bundle, Reporter reporter)
        {
            _bundle = bundle;
            _payload = bundle.Payload;
            _c = bundle.Config;
            _r = reporter;
        }

        public void Run(string dir, bool desktop, bool startMenu)
        {
            var clock = Stopwatch.StartNew();
            dir = Paths.Normalize(dir);
            string installedDir = _env.InstalledDir();
            string installedVersion = _env.InstalledVersion();
            bool upgrade = installedDir != null && Paths.Same(installedDir, dir);
            string previousVersion = upgrade ? installedVersion ?? "" : "";

            _r.Log(Strings.T("log.start", "version", _c.Version));
            if (_env.Sandbox) _r.Log(Strings.T("log.sandbox", "dir", _env.SandboxRoot));
            _r.Log(Strings.T("log.target", "dir", dir));
            if (upgrade && !string.IsNullOrEmpty(installedVersion))
                _r.Log(Strings.T("log.upgrade", "old", installedVersion, "new", _c.Version));

            // 1. verify every block (the install folder is not touched yet)
            _r.Log(Strings.T("log.verify"));
            _payload.Verify(f => _r.Progress("verify", 0.04 * f));
            _r.Log(Strings.T("log.verifyOk", "n", _payload.Files.Count, "size", Paths.FormatSize(_payload.TotalSize)));

            // 2. close running copies
            _r.Progress("close", 0.04);
            RunningApps.Close(new[] { dir }, _c, dir, previousVersion, _r.Log);

            // 3. extract
            _r.Progress("extract", 0.06, 0, _payload.Files.Count);
            Directory.CreateDirectory(dir);
            _r.Log(Strings.T("log.extracting", "dir", dir));
            var extractClock = Stopwatch.StartNew();
            FileOps.Log = _r.Log;
            FileOps.RemoveLockedLeftovers(dir);
            _payload.Extract(dir,
                entry =>
                {
                    _files++;
                    _r.Log(Strings.T("log.file", "file", entry.Path.Replace('/', '\\')));
                    ReportExtract();
                },
                bytes =>
                {
                    _bytes = bytes;
                    ReportExtract();
                },
                // default settings shipped in the package must not overwrite what the user already changed
                entry =>
                {
                    if (!Manifest.IsUserData(_c, entry.Path)) return false;
                    _r.Log(Strings.T("log.keepUserData", "file", entry.Path.Replace('/', '\\')));
                    return true;
                });
            _r.Log(Strings.T("log.extracted", "n", _payload.Files.Count, "seconds", extractClock.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)));

            // 4. program files of the old version that the new one no longer has
            _r.Progress("finish", 0.9);
            RemoveStaleFiles(dir);

            // 5. extra folders, write permission for Users
            if (_c.CreateFolders.Count > 0)
            {
                _r.Log(Strings.T("log.folders", "items", string.Join(", ", _c.CreateFolders)));
                foreach (string folder in _c.CreateFolders)
                {
                    try { Directory.CreateDirectory(Paths.Under(dir, folder)); }
                    catch (InvalidDataException) { }
                }
            }
            _r.Progress("finish", 0.92);
            if (_c.GrantUsersWrite && _c.Machine) GrantUsers(dir);

            // 6. uninstaller and file list
            _r.Progress("finish", 0.96);
            _r.Log(Strings.T("log.uninstaller"));
            string uninstaller = Path.Combine(dir, AppConfig.UninstallerName);
            FileOps.Guard(uninstaller, () => _bundle.WriteUninstaller(uninstaller));
            Manifest.Write(dir, _c, _payload.Files.Select(f => f.Path.Replace('/', '\\')));

            // 7. registry
            WriteRegistry(dir);

            // 8. shortcuts
            _r.Progress("finish", 0.98);
            Shortcuts(dir, desktop, startMenu);

            // 9. hook
            if (_c.AfterInstall != null)
            {
                _r.Progress("hook", 0.99);
                Hooks.Run(_c.AfterInstall, dir, _c.Version, previousVersion, _r);
            }

            _r.Log(Strings.T("log.done", "seconds", clock.Elapsed.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)));
            _r.Progress("done", 1);
            _r.CopyTo(Path.Combine(dir, AppConfig.LogName));
        }

        void ReportExtract() =>
            _r.Progress("extract", 0.06 + 0.84 * (_payload.TotalSize > 0 ? _bytes / (double)_payload.TotalSize : 1), _files, _payload.Files.Count);

        void RemoveStaleFiles(string dir)
        {
            List<string> old = Manifest.Read(dir);
            if (old == null) return;
            var now = new HashSet<string>(_payload.Files.Select(f => f.Path.Replace('/', '\\')), StringComparer.OrdinalIgnoreCase);
            int removed = 0;
            foreach (string rel in old)
            {
                if (now.Contains(rel) || Manifest.IsUserData(_c, rel) || Manifest.IsReserved(rel)) continue;
                string full;
                try { full = Paths.Under(dir, rel); }
                catch (InvalidDataException) { continue; }
                if (!File.Exists(full)) continue;
                if (FileOps.TryDelete(full))
                {
                    removed++;
                    _r.Log(Strings.T("log.stale", "file", rel));
                    FileOps.RemoveEmptyParents(Path.GetDirectoryName(full), dir);
                }
            }
            if (removed > 0) _r.Log(Strings.T("log.staleCount", "n", removed));
        }

        void GrantUsers(string dir)
        {
            _r.Log(Strings.T("log.acl"));
            try
            {
                // S-1-5-32-545 = Users, independent of the Windows language
                var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "icacls.exe"),
                    Paths.Quote(dir) + " /grant *S-1-5-32-545:(OI)(CI)M /T /Q")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using (Process p = Process.Start(psi))
                {
                    var error = p.StandardError.ReadToEndAsync();
                    p.StandardOutput.ReadToEnd();
                    p.WaitForExit();
                    if (p.ExitCode != 0)
                        _r.Log(Strings.T("log.aclFailed", "error", (error.Result ?? "").Trim() + " (" + p.ExitCode + ")"));
                }
            }
            catch (Exception e)
            {
                _r.Log(Strings.T("log.aclFailed", "error", e.Message));
            }
        }

        void WriteRegistry(string dir)
        {
            _r.Log(Strings.T("log.registry"));
            using (RegistryKey key = _env.CreateKey(_c.Id))
            {
                key.SetValue("InstallDir", dir);
                key.SetValue("Version", _c.Version);
            }
            string uninstaller = Path.Combine(dir, AppConfig.UninstallerName);
            using (RegistryKey key = _env.CreateKey(_c.UninstallKey))
            {
                key.SetValue("DisplayName", _c.Name);
                key.SetValue("DisplayVersion", _c.Version);
                if (_c.Publisher.Length > 0) key.SetValue("Publisher", _c.Publisher);
                key.SetValue("InstallLocation", dir);
                key.SetValue("UninstallString", "\"" + uninstaller + "\"");
                key.SetValue("QuietUninstallString", "\"" + uninstaller + "\" /S");
                key.SetValue("DisplayIcon", Path.Combine(dir, _c.Exe));
                if (_c.Homepage.Length > 0) key.SetValue("URLInfoAbout", _c.Homepage);
                key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
                key.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, _payload.TotalSize / 1024), RegistryValueKind.DWord);
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
        }

        void Shortcuts(string dir, bool desktop, bool startMenu)
        {
            string exe = Path.Combine(dir, _c.Exe);
            string desktopLink = _env.DesktopLink;
            if (desktop)
            {
                Native.CreateShortcut(desktopLink, exe, _c.ShortcutArgs, Strings.AppName);
                _r.Log(Strings.T("log.shortcut", "file", desktopLink));
            }
            else if (File.Exists(desktopLink) && FileOps.TryDelete(desktopLink))
            {
                _r.Log(Strings.T("log.shortcutRemoved", "file", desktopLink));
            }

            // own Start menu folder: rebuilt every time (the uninstall shortcut's name follows the UI language);
            // without a folder only our own links in Programs are touched
            bool hadMenu = RemoveMenuEntries(_env);
            if (startMenu)
            {
                Directory.CreateDirectory(_env.MenuFolder);
                Native.CreateShortcut(_env.MenuLink, exe, _c.ShortcutArgs, Strings.AppName);
                if (_c.UninstallShortcut && _c.StartMenuFolder.Length > 0)
                    Native.CreateShortcut(Path.Combine(_env.MenuFolder, SafeName(Strings.T("shortcut.uninstall")) + ".lnk"),
                        Path.Combine(dir, AppConfig.UninstallerName), "", Strings.T("title.uninstall"));
                _r.Log(Strings.T("log.shortcut", "file", _c.StartMenuFolder.Length > 0 ? _env.MenuFolder : _env.MenuLink));
            }
            else if (hadMenu)
            {
                _r.Log(Strings.T("log.shortcutRemoved", "file", _env.MenuFolder));
            }
        }

        static string SafeName(string name) => string.Concat(name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));

        /// <summary>Removes the app's Start menu entries; returns whether there were any.</summary>
        public static bool RemoveMenuEntries(Env env)
        {
            try
            {
                if (env.Config.StartMenuFolder.Length > 0)
                {
                    if (!Directory.Exists(env.MenuFolder)) return false;
                    Directory.Delete(env.MenuFolder, true);
                    return true;
                }
                return File.Exists(env.MenuLink) && FileOps.TryDelete(env.MenuLink);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>Uninstall: close running copies → hook → delete program files (or everything) → shortcuts → registry.</summary>
    sealed class UninstallEngine
    {
        readonly AppConfig _c;
        readonly Reporter _r;
        readonly Env _env = Env.Current;
        readonly Func<string, bool> _defer;
        readonly List<string> _deferred;

        /// <param name="defer">files that may stay for a moment (the Uninstall.exe of a parent process that waits for us)</param>
        public UninstallEngine(AppConfig config, Reporter reporter, Func<string, bool> defer, List<string> deferred)
        {
            _c = config;
            _r = reporter;
            _defer = defer;
            _deferred = deferred;
        }

        /// <summary>Returns the folder that is left (user data kept), or null when everything is gone.</summary>
        public string Run(string dir, bool removeData)
        {
            dir = Paths.Normalize(dir);
            string version = _env.InstalledVersion() ?? "";
            _r.Log(Strings.T("log.uStart", "dir", dir));
            if (_env.Sandbox) _r.Log(Strings.T("log.sandbox", "dir", _env.SandboxRoot));
            _r.Progress("close", 0.02);
            RunningApps.Close(new[] { dir }, _c, dir, version, _r.Log);

            if (_c.BeforeUninstall != null)
            {
                _r.Progress("hook", 0.04);
                Hooks.Run(_c.BeforeUninstall, dir, version, version, _r);
            }

            int locked;
            if (removeData)
            {
                _r.Log(Strings.T("log.uAll"));
                int total = Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Count() : 0;
                locked = FileOps.DeleteTree(dir, n => _r.Progress("remove", 0.05 + 0.85 * n / Math.Max(1, total), n, total), _defer, _deferred);
                _r.Log(Strings.T("log.uRemoved", "n", total - locked));
            }
            else
            {
                locked = RemoveProgramFiles(dir);
            }
            if (locked > 0) _r.Log(Strings.T("log.uLocked", "n", locked));

            _r.Progress("finish", 0.92);
            var links = new[] { Path.Combine(_env.UserDesktop, _c.ShortcutName + ".lnk"), Path.Combine(_env.CommonDesktop, _c.ShortcutName + ".lnk") };
            foreach (string link in links.Distinct(StringComparer.OrdinalIgnoreCase))
                if (File.Exists(link) && FileOps.TryDelete(link)) _r.Log(Strings.T("log.shortcutRemoved", "file", link));
            foreach (string programs in new[] { _env.UserPrograms, _env.CommonPrograms }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (_c.StartMenuFolder.Length > 0)
                    {
                        string menu = Path.Combine(programs, _c.StartMenuFolder);
                        if (!Directory.Exists(menu)) continue;
                        Directory.Delete(menu, true);
                        _r.Log(Strings.T("log.shortcutRemoved", "file", menu));
                    }
                    else
                    {
                        string link = Path.Combine(programs, _c.ShortcutName + ".lnk");
                        if (File.Exists(link) && FileOps.TryDelete(link)) _r.Log(Strings.T("log.shortcutRemoved", "file", link));
                    }
                }
                catch (Exception)
                {
                }
            }

            _r.Log(Strings.T("log.uRegistry"));
            _env.DeleteKey(_c.UninstallKey);
            _env.DeleteKey(_c.Id);

            _r.Log(Strings.T("log.uDone"));
            _r.Progress("done", 1);
            return Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any(e => !IsDeferred(e)) ? dir : null;
        }

        bool IsDeferred(string path) => _deferred != null && _deferred.Any(d => string.Equals(d, path, StringComparison.OrdinalIgnoreCase));

        /// <summary>Deletes the files in the manifest (plus generated and reserved ones), keeps user data. Returns how many are locked.</summary>
        int RemoveProgramFiles(string dir)
        {
            _r.Log(Strings.T("log.uFiles"));
            if (!Directory.Exists(dir)) return 0;
            List<string> files = Manifest.Read(dir);
            if (files == null)
            {
                // no manifest: everything except user data
                files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                    .Select(f => f.Substring(dir.Length).TrimStart('\\')).ToList();
            }
            var generatedFolders = new List<string>();
            foreach (string g in _c.Generated)
            {
                string full;
                try { full = Paths.Under(dir, g); }
                catch (InvalidDataException) { continue; }
                if (Directory.Exists(full)) generatedFolders.Add(full);
                else files.Add(g);
            }
            files.AddRange(AppConfig.Reserved);

            int removed = 0, locked = 0, done = 0;
            foreach (string rel in files.Distinct(StringComparer.OrdinalIgnoreCase).ToList())
            {
                done++;
                if (Manifest.IsUserData(_c, rel)) continue;
                string full;
                try { full = Paths.Under(dir, rel); }
                catch (InvalidDataException) { continue; }
                if (!File.Exists(full)) continue;
                if (FileOps.DeleteOrSchedule(full, _defer, _deferred))
                {
                    if (!IsDeferred(full)) removed++;
                }
                else locked++;
                if (done % 25 == 0) _r.Progress("remove", 0.05 + 0.85 * done / files.Count, done, files.Count);
            }
            foreach (string folder in generatedFolders)
                if (!Manifest.IsUserData(_c, folder.Substring(dir.Length).TrimStart('\\')))
                    locked += FileOps.DeleteTree(folder, null, _defer, _deferred);
            _r.Log(Strings.T("log.uRemoved", "n", removed));
            FileOps.RemoveLockedLeftovers(dir);
            FileOps.RemoveEmptyFolders(dir);

            var kept = _c.UserData.Where(u => File.Exists(Path.Combine(dir, u.Path)) || Directory.Exists(Path.Combine(dir, u.Path)))
                .Select(u => u.Path).ToList();
            if (kept.Count > 0) _r.Log(Strings.T("log.uKept", "items", string.Join(", ", kept)));
            return locked;
        }
    }
}
