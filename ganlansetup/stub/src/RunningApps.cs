using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;

namespace GanlanSetup
{
    /// <summary>
    /// Finds and closes running copies of the app — by the folder their exe lives in, never by process name,
    /// so a test install in another folder never closes the copy the user is working with.
    /// </summary>
    static class RunningApps
    {
        static List<string> Roots(IEnumerable<string> dirs) =>
            dirs.Where(d => !string.IsNullOrWhiteSpace(d)).Select(Paths.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        /// <summary>Processes whose exe is inside these folders (path, process).</summary>
        public static List<KeyValuePair<string, Process>> Under(IEnumerable<string> dirs)
        {
            var roots = Roots(dirs);
            var result = new List<KeyValuePair<string, Process>>();
            if (roots.Count == 0) return result;
            int self = Process.GetCurrentProcess().Id;
            foreach (Process p in Process.GetProcesses())
            {
                string path = p.Id == self ? null : Native.ProcessPath(p.Id);
                // our own Uninstall.exe is never "the app": with /S it is the parent waiting for this temp copy
                if (path != null && string.Equals(Path.GetFileName(path), AppConfig.UninstallerName, StringComparison.OrdinalIgnoreCase)
                    && roots.Any(r => Paths.Same(Path.GetDirectoryName(path), r)))
                    path = null;
                if (path != null && roots.Any(r => Paths.IsInside(path, r)))
                    result.Add(new KeyValuePair<string, Process>(path, p));
                else
                    p.Dispose();
            }
            return result;
        }

        static List<string> NamesUnder(IEnumerable<string> dirs)
        {
            var list = Under(dirs);
            var names = list.Select(item => Path.GetFileName(item.Key)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var item in list) item.Value.Dispose();
            return names;
        }

        public static bool AnyUnder(params string[] dirs)
        {
            try
            {
                return NamesUnder(dirs).Count > 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Graceful first (close.quitUrl, close.quitCommand; skipped in sandbox mode), wait up to close.waitSeconds,
        /// then force-close what is left if close.kill — otherwise stop with an error naming the programs.
        /// </summary>
        public static void Close(IEnumerable<string> dirs, AppConfig config, string installDir, string version, Action<string> log)
        {
            var roots = Roots(dirs);
            if (NamesUnder(roots).Count == 0) return;
            log(Strings.T("log.closing"));

            bool asked = false;
            bool graceful = config.QuitUrl.Length > 0 || config.QuitCommand.Length > 0;
            if (graceful && Env.Current.Sandbox)
            {
                log(Strings.T("log.quitSkipped"));
            }
            else if (graceful)
            {
                if (config.QuitUrl.Length > 0 && AskQuit(config.QuitUrl))
                {
                    log(Strings.T("log.askedQuit"));
                    asked = true;
                }
                if (config.QuitCommand.Length > 0)
                {
                    string exe = Shell.ProgramPath(Shell.Expand(config.QuitCommand, installDir, version, version), installDir);
                    try
                    {
                        if (File.Exists(exe))
                        {
                            using (Process.Start(new ProcessStartInfo(exe, Shell.Expand(config.QuitArgs, installDir, version, version))
                            {
                                UseShellExecute = false,
                                CreateNoWindow = true,
                                WorkingDirectory = installDir,
                            }))
                            {
                            }
                            log(Strings.T("log.quitCommand", "file", exe));
                            asked = true;
                        }
                    }
                    catch (Exception e)
                    {
                        log(Strings.T("log.hookFailed", "file", Path.GetFileName(exe), "error", e.Message));
                    }
                }
                if (asked)
                {
                    var deadline = DateTime.UtcNow.AddSeconds(config.WaitSeconds);
                    while (DateTime.UtcNow < deadline)
                    {
                        Thread.Sleep(300);
                        if (NamesUnder(roots).Count == 0)
                        {
                            log(Strings.T("log.exited"));
                            break;
                        }
                    }
                }
            }

            if (!config.Kill)
            {
                var left = NamesUnder(roots);
                if (left.Count > 0) throw new SetupException(Strings.T("err.stillRunning", "who", string.Join(" / ", left)));
                return;
            }

            foreach (var item in Under(roots))
            {
                using (Process p = item.Value)
                {
                    try
                    {
                        p.Kill();
                        p.WaitForExit(5000);
                        log(Strings.T("log.killed", "file", Path.GetFileName(item.Key)));
                    }
                    catch (Exception)
                    {
                        // already gone, or no permission (writing its files will then report "in use")
                    }
                }
            }
            Thread.Sleep(300);
        }

        /// <summary>POST {} to the app's quit URL; any 2xx answer counts as "asked".</summary>
        static bool AskQuit(string url)
        {
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = "POST";
                request.ContentType = "application/json";
                request.Timeout = 3000;
                request.Proxy = null;
                byte[] body = Encoding.UTF8.GetBytes("{}");
                request.ContentLength = body.Length;
                using (Stream s = request.GetRequestStream()) s.Write(body, 0, body.Length);
                using (var response = (HttpWebResponse)request.GetResponse())
                    return (int)response.StatusCode >= 200 && (int)response.StatusCode < 300;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
