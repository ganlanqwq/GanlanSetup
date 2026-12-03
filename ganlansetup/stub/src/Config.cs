using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace GanlanSetup
{
    /// <summary>One entry of userData: a path relative to the install folder plus optional labels per language.</summary>
    sealed class UserDataItem
    {
        public string Path;
        public Dictionary<string, object> Labels = new Dictionary<string, object>();

        public string Label(string lang)
        {
            if (Labels.TryGetValue(lang, out object v) && v is string s && s.Length > 0) return s;
            if (Labels.TryGetValue("en", out v) && v is string e && e.Length > 0) return e;
            return Path;
        }
    }

    /// <summary>A hook (afterInstall / beforeUninstall): run a program from the install folder.</summary>
    sealed class Hook
    {
        public string Run, Args;
        public bool Wait = true, Required, InSandbox;
        public int TimeoutSeconds = 60;
    }

    /// <summary>
    /// The runtime config (setup.json inside the APP section). The packer already filled in every default,
    /// the defaults here only matter for hand-made or older bundles. See docs/format.md, section 2.
    /// </summary>
    sealed class AppConfig
    {
        public Dictionary<string, object> Raw;

        // app
        public string Id, Name, Version, Publisher, Homepage, Exe;
        // install
        public string Scope, DefaultDir, DirName, RegistryView;
        public bool AllowChangeDir, GrantUsersWrite;
        public List<string> CreateFolders;
        // shortcuts
        public bool Desktop, StartMenu, OfferDesktop, OfferStartMenu, UninstallShortcut, AllUsers;
        public string ShortcutName, StartMenuFolder, ShortcutArgs;
        // data
        public List<UserDataItem> UserData;
        public List<string> Generated;
        // close
        public string QuitUrl, QuitCommand, QuitArgs;
        public int WaitSeconds;
        public bool Kill;
        // hooks
        public Hook AfterInstall, BeforeUninstall;
        // finish
        public bool FinishLaunch;
        public string LaunchArgs;
        // ui
        public Dictionary<string, object> Ui, Finish;
        public int WindowWidth, WindowHeight;
        public List<string> Languages;
        public string DefaultLanguage;

        public bool Machine => Scope == "machine";

        public const string UninstallerName = "Uninstall.exe";
        public const string ManifestName = "install-manifest.txt";
        public const string LogName = "install.log";
        public static readonly string[] Reserved = { UninstallerName, ManifestName, LogName };

        public string UninstallKey => @"Microsoft\Windows\CurrentVersion\Uninstall\" + Id;

        public static AppConfig Parse(Dictionary<string, object> raw)
        {
            var c = new AppConfig { Raw = raw };
            var app = Obj(raw, "app");
            c.Id = Str(app, "id", null);
            c.Name = Str(app, "name", null);
            c.Version = Str(app, "version", "");
            c.Publisher = Str(app, "publisher", "");
            c.Homepage = Str(app, "homepage", "");
            c.Exe = Rel(Str(app, "exe", null));
            if (string.IsNullOrWhiteSpace(c.Id) || string.IsNullOrWhiteSpace(c.Name) || string.IsNullOrWhiteSpace(c.Exe))
                throw new FormatException("setup.json: app.id, app.name and app.exe are required");
            if (c.Id.Any(ch => !(char.IsLetterOrDigit(ch) && ch < 128) && ch != '.' && ch != '_' && ch != '-'))
                throw new FormatException("setup.json: app.id may only contain A-Z a-z 0-9 . _ -");

            var install = Obj(raw, "install");
            c.Scope = Str(install, "scope", "user") == "machine" ? "machine" : "user";
            c.DirName = Str(install, "dirName", c.Name);
            c.DefaultDir = Str(install, "defaultDir", (c.Machine ? @"{ProgramFiles}\" : @"{LocalAppData}\Programs\") + c.DirName);
            c.RegistryView = Str(install, "registryView", "64") == "32" ? "32" : "64";
            c.AllowChangeDir = Bool(install, "allowChangeDir", true);
            c.GrantUsersWrite = Bool(install, "grantUsersWrite", false);
            c.CreateFolders = StrList(install, "createFolders").Select(Rel).ToList();

            var sc = Obj(raw, "shortcuts");
            c.OfferDesktop = Bool(sc, "offerDesktop", true);
            c.OfferStartMenu = Bool(sc, "offerStartMenu", true);
            c.Desktop = c.OfferDesktop && Bool(sc, "desktop", true);
            c.StartMenu = c.OfferStartMenu && Bool(sc, "startMenu", true);
            c.ShortcutName = Str(sc, "name", c.Name);
            c.StartMenuFolder = Str(sc, "startMenuFolder", c.Name) ?? "";
            c.UninstallShortcut = Bool(sc, "uninstallShortcut", true);
            c.AllUsers = Bool(sc, "allUsers", false);
            c.ShortcutArgs = Str(sc, "args", "");

            c.UserData = new List<UserDataItem>();
            if (raw.TryGetValue("userData", out object ud) && ud is IEnumerable list && !(ud is string))
            {
                foreach (object item in list)
                {
                    if (item is string s) c.UserData.Add(new UserDataItem { Path = Rel(s) });
                    else if (item is Dictionary<string, object> d && Str(d, "path", null) is string p)
                        c.UserData.Add(new UserDataItem { Path = Rel(p), Labels = Obj(d, "label") });
                }
            }
            c.Generated = StrList(raw, "generated").Select(Rel).ToList();

            var close = Obj(raw, "close");
            c.QuitUrl = Str(close, "quitUrl", "");
            c.QuitCommand = Str(close, "quitCommand", "");
            c.QuitArgs = Str(close, "quitArgs", "");
            c.WaitSeconds = Math.Max(0, Int(close, "waitSeconds", 10));
            c.Kill = Bool(close, "kill", true);

            var hooks = Obj(raw, "hooks");
            c.AfterInstall = ParseHook(hooks, "afterInstall");
            c.BeforeUninstall = ParseHook(hooks, "beforeUninstall");

            c.Finish = Obj(raw, "finish");
            c.FinishLaunch = Bool(c.Finish, "launch", true);
            c.LaunchArgs = Str(c.Finish, "launchArgs", "");

            c.Ui = Obj(raw, "ui");
            var window = Obj(c.Ui, "window");
            c.WindowWidth = Math.Max(480, Int(window, "width", 760));
            c.WindowHeight = Math.Max(360, Int(window, "height", 540));
            c.Languages = StrList(c.Ui, "languages");
            if (c.Languages.Count == 0) c.Languages.Add("en");
            c.DefaultLanguage = Str(c.Ui, "defaultLanguage", c.Languages[0]);
            if (!c.Languages.Contains(c.DefaultLanguage)) c.DefaultLanguage = c.Languages[0];
            return c;
        }

        static Hook ParseHook(Dictionary<string, object> hooks, string name)
        {
            if (!hooks.TryGetValue(name, out object v) || !(v is Dictionary<string, object> h)) return null;
            string run = Str(h, "run", "");
            if (string.IsNullOrWhiteSpace(run)) return null;
            return new Hook
            {
                Run = run,
                Args = Str(h, "args", ""),
                Wait = Bool(h, "wait", true),
                TimeoutSeconds = Math.Max(1, Int(h, "timeoutSeconds", 60)),
                Required = Bool(h, "required", false),
                InSandbox = Bool(h, "inSandbox", false),
            };
        }

        /// <summary>Relative path inside the install folder, with backslashes.</summary>
        static string Rel(string path) => path?.Replace('/', '\\').Trim().TrimStart('\\').TrimEnd('\\');

        // ---------- JSON helpers (JavaScriptSerializer gives Dictionary / object[] / int / decimal / bool / string) ----------

        public static Dictionary<string, object> Obj(Dictionary<string, object> d, string key) =>
            d != null && d.TryGetValue(key, out object v) && v is Dictionary<string, object> o ? o : new Dictionary<string, object>();

        public static string Str(Dictionary<string, object> d, string key, string fallback) =>
            d != null && d.TryGetValue(key, out object v) && v is string s ? s : fallback;

        public static bool Bool(Dictionary<string, object> d, string key, bool fallback) =>
            d != null && d.TryGetValue(key, out object v) && v is bool b ? b : fallback;

        public static int Int(Dictionary<string, object> d, string key, int fallback)
        {
            if (d == null || !d.TryGetValue(key, out object v) || v == null) return fallback;
            try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); }
            catch (Exception) { return fallback; }
        }

        public static List<string> StrList(Dictionary<string, object> d, string key)
        {
            var result = new List<string>();
            if (d != null && d.TryGetValue(key, out object v) && v is IEnumerable list && !(v is string))
                foreach (object item in list)
                    if (item is string s && s.Trim().Length > 0) result.Add(s);
            return result;
        }
    }
}
