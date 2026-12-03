using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace GanlanSetup
{
    /// <summary>
    /// Where things go: registry root, desktop, Start menu, default install folder.
    /// scope "user" → HKCU; scope "machine" → HKLM (registryView 64/32).
    /// With GANLANSETUP_SANDBOX=folder everything moves into that folder (testing: no elevation, the real install is untouched).
    /// </summary>
    sealed class Env
    {
        public static Env Current { get; private set; }

        public readonly AppConfig Config;
        public readonly string SandboxRoot;
        public readonly string SandboxKey;   // Software\GanlanSetupSandbox\<8 hex>
        public bool Sandbox => SandboxRoot != null;

        Env(AppConfig config)
        {
            Config = config;
            string root = Environment.GetEnvironmentVariable("GANLANSETUP_SANDBOX");
            if (string.IsNullOrWhiteSpace(root)) return;
            SandboxRoot = Paths.Normalize(root);
            string hash;
            using (var sha = SHA256.Create())
                hash = string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(SandboxRoot.ToLowerInvariant())).Take(4).Select(b => b.ToString("x2")));
            SandboxKey = @"Software\GanlanSetupSandbox\" + hash;
            try
            {
                Directory.CreateDirectory(SandboxRoot);
                File.WriteAllText(Path.Combine(SandboxRoot, "sandbox.json"),
                    Json.Serialize(new Dictionary<string, object> { ["registryRoot"] = SandboxKey }), new UTF8Encoding(false));
            }
            catch (Exception)
            {
            }
        }

        public static void Init(AppConfig config) => Current = new Env(config);

        /// <summary>
        /// GANLANSETUP_CAPTURE=&lt;file.png&gt; (only together with the sandbox): the window stays off-screen, never takes
        /// focus or a taskbar button, saves the rendered page as PNG once it is ready, and exits with 0.
        /// Lets `ganlan-setup preview --real` and the `window` test check the real stub + page without showing anything.
        /// </summary>
        public string CapturePath
        {
            get
            {
                if (!Sandbox) return null;
                string path = Environment.GetEnvironmentVariable("GANLANSETUP_CAPTURE");
                return string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path.Trim());
            }
        }

        public static bool IsAdmin()
        {
            using (var id = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }

        /// <summary>The SOFTWARE key everything is written under.</summary>
        RegistryKey SoftwareRoot(bool writable)
        {
            if (Sandbox) return Registry.CurrentUser.CreateSubKey(SandboxKey + @"\SOFTWARE");
            if (!Config.Machine) return Registry.CurrentUser.OpenSubKey("SOFTWARE", writable);
            var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, Config.RegistryView == "32" ? RegistryView.Registry32 : RegistryView.Registry64);
            return hklm.OpenSubKey("SOFTWARE", writable);
        }

        public string ReadString(string subKey, string name)
        {
            using (var root = SoftwareRoot(false))
            using (var key = root?.OpenSubKey(subKey))
                return key?.GetValue(name) as string;
        }

        public RegistryKey CreateKey(string subKey)
        {
            using (var root = SoftwareRoot(true))
                return root.CreateSubKey(subKey);
        }

        public void DeleteKey(string subKey)
        {
            using (var root = SoftwareRoot(true))
                root?.DeleteSubKeyTree(subKey, false);
        }

        string SandboxDir(string name)
        {
            string dir = Path.Combine(SandboxRoot, name);
            Directory.CreateDirectory(dir);
            return dir;
        }

        public string UserDesktop => Sandbox ? SandboxDir("Desktop") : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        public string UserPrograms => Sandbox ? SandboxDir("StartMenu") : Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        public string CommonDesktop => Sandbox ? SandboxDir("CommonDesktop") : Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        public string CommonPrograms => Sandbox ? SandboxDir("CommonStartMenu") : Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);

        bool AllUsersShortcuts => Config.Machine && Config.AllUsers;
        public string Desktop => AllUsersShortcuts ? CommonDesktop : UserDesktop;
        public string Programs => AllUsersShortcuts ? CommonPrograms : UserPrograms;

        public string DesktopLink => Path.Combine(Desktop, Config.ShortcutName + ".lnk");
        /// <summary>Start menu folder of the app, or the Programs folder itself when startMenuFolder is "".</summary>
        public string MenuFolder => Config.StartMenuFolder.Length > 0 ? Path.Combine(Programs, Config.StartMenuFolder) : Programs;
        public string MenuLink => Path.Combine(MenuFolder, Config.ShortcutName + ".lnk");

        public string DefaultInstallDir => Sandbox ? Path.Combine(SandboxRoot, "Program") : Paths.Normalize(ExpandFolders(Config.DefaultDir));

        /// <summary>{ProgramFiles} {ProgramFilesX86} {LocalAppData} {AppData} {UserProfile} and %VARIABLES%.</summary>
        public static string ExpandFolders(string text)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ProgramFiles"] = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                ["ProgramFilesX86"] = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                ["LocalAppData"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                ["AppData"] = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                ["UserProfile"] = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            };
            foreach (var kv in map) text = text.Replace("{" + kv.Key + "}", kv.Value);
            return Environment.ExpandEnvironmentVariables(text);
        }

        /// <summary>The installed folder recorded in the registry (only if the main exe is still there).</summary>
        public string InstalledDir()
        {
            string dir = ReadString(Config.Id, "InstallDir");
            if (string.IsNullOrWhiteSpace(dir)) return null;
            try
            {
                dir = Paths.Normalize(dir);
                return File.Exists(Path.Combine(dir, Config.Exe)) ? dir : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        public string InstalledVersion() => ReadString(Config.UninstallKey, "DisplayVersion");
    }

    static class Paths
    {
        public static string Normalize(string path)
        {
            string full = Path.GetFullPath(path.Trim().Trim('"'));
            string root = Path.GetPathRoot(full);
            return full.Length > root.Length ? full.TrimEnd('\\', '/') : full;
        }

        public static bool Same(string a, string b) =>
            string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

        /// <summary>path is inside dir (dir itself does not count).</summary>
        public static bool IsInside(string path, string dir)
        {
            string d = Normalize(dir).TrimEnd('\\') + "\\";
            return Path.GetFullPath(path).StartsWith(d, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Relative path from the package → full path in the install folder; anything escaping it is rejected.</summary>
        public static string Under(string dir, string relative)
        {
            if (string.IsNullOrEmpty(relative) || Path.IsPathRooted(relative) || relative.Split('/', '\\').Contains(".."))
                throw new InvalidDataException("bad path: " + relative);
            string full = Path.GetFullPath(Path.Combine(dir, relative.Replace('/', '\\')));
            if (!IsInside(full, dir)) throw new InvalidDataException("bad path: " + relative);
            return full;
        }

        public static string Quote(string arg)
        {
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return arg;
            // CommandLineToArgvW: backslashes before a quote must be doubled
            var sb = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"') sb.Append('\\', slashes * 2 + 1).Append('"');
                else sb.Append('\\', slashes).Append(c);
                slashes = 0;
            }
            return sb.Append('\\', slashes * 2).Append('"').ToString();
        }

        public static string FormatSize(long bytes)
        {
            if (bytes >= 1L << 30) return (bytes / (double)(1L << 30)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " GB";
            if (bytes >= 1L << 20) return (bytes / (double)(1L << 20)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " MB";
            return Math.Max(1, (bytes + 1023) / 1024) + " KB";
        }
    }

    /// <summary>
    /// Command line (docs/format.md, section 3): /S, /D=dir (last, may contain spaces), --remove-data, --lang, --log,
    /// --no-desktop, --no-startmenu, --devtools. Internal: --elevated, --from-temp, --dir.
    /// </summary>
    sealed class Options
    {
        public bool Silent, Elevated, FromTemp, RemoveData, DevTools, NoDesktop, NoStartMenu;
        public string Dir, Lang, LogFile;
        public string Error;   // set when the command line is invalid (exit code 5)
        readonly List<string> _passthrough = new List<string>();

        public static Options Parse(string[] args)
        {
            var o = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a.StartsWith("/D=", StringComparison.OrdinalIgnoreCase))
                {
                    o.Dir = string.Join(" ", new[] { a.Substring(3) }.Concat(args.Skip(i + 1)));
                    if (o.Dir.Trim().Length == 0) o.Error = "/D= needs a folder";
                    break;
                }
                switch (a.ToLowerInvariant())
                {
                    case "/s": o.Silent = true; o._passthrough.Add("/S"); break;
                    case "--remove-data": o.RemoveData = true; o._passthrough.Add(a); break;
                    case "--devtools": o.DevTools = true; o._passthrough.Add(a); break;
                    case "--no-desktop": o.NoDesktop = true; o._passthrough.Add(a); break;
                    case "--no-startmenu": o.NoStartMenu = true; o._passthrough.Add(a); break;
                    case "--elevated": o.Elevated = true; break;
                    case "--from-temp": o.FromTemp = true; break;
                    case "--lang":
                    case "--log":
                    case "--dir":
                        if (i + 1 >= args.Length) { o.Error = a + " needs a value"; break; }
                        string value = args[++i];
                        if (a.Equals("--lang", StringComparison.OrdinalIgnoreCase)) o.Lang = value;
                        else if (a.Equals("--log", StringComparison.OrdinalIgnoreCase)) o.LogFile = value;
                        else o.Dir = value;
                        break;
                    default:
                        o.Error = "unknown argument: " + a;
                        break;
                }
            }
            return o;
        }

        /// <summary>Command line for relaunching ourselves (folder via --dir, so spaces in /D= are no problem).</summary>
        public string CommandLine(params string[] extra)
        {
            var parts = new List<string>(_passthrough);
            if (Lang != null) { parts.Add("--lang"); parts.Add(Paths.Quote(Lang)); }
            if (LogFile != null) { parts.Add("--log"); parts.Add(Paths.Quote(Path.GetFullPath(LogFile))); }
            if (Dir != null) { parts.Add("--dir"); parts.Add(Paths.Quote(Dir)); }
            parts.AddRange(extra);
            return string.Join(" ", parts);
        }
    }
}
