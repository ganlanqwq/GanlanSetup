using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace GanlanSetup
{
    /// <summary>
    /// Texts of the stub (logs, errors, message boxes) and the table sent to the page.
    /// Source: strings.json in the APP section ({lang: {key: text}}); fallback: the English table embedded in the stub
    /// (i18n/en.shell.json), so even a damaged package can say what is wrong. Placeholders are named: {app}, {dir}, …
    /// </summary>
    static class Strings
    {
        public static string Lang { get; private set; } = "en";
        static Dictionary<string, string> _table = new Dictionary<string, string>();
        static Dictionary<string, string> _en = new Dictionary<string, string>();
        static Dictionary<string, string> _builtin;
        static string _appName = "";

        static Dictionary<string, string> Builtin
        {
            get
            {
                if (_builtin != null) return _builtin;
                _builtin = new Dictionary<string, string>();
                try
                {
                    using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("en.shell.json"))
                    using (var reader = new StreamReader(s, Encoding.UTF8))
                        _builtin = Flatten(Json.Parse(reader.ReadToEnd()));
                }
                catch (Exception)
                {
                }
                return _builtin;
            }
        }

        static Dictionary<string, string> Flatten(object table)
        {
            var result = new Dictionary<string, string>();
            if (table is Dictionary<string, object> d)
                foreach (var kv in d)
                    if (kv.Value is string s) result[kv.Key] = s;
            return result;
        }

        /// <summary>Chooses the language (--lang, else the Windows display language, else ui.defaultLanguage) and loads its table.</summary>
        public static void Init(Dictionary<string, object> stringsJson, AppConfig config, string requested)
        {
            _appName = config.Name;
            Lang = Match(config.Languages, requested)
                ?? Match(config.Languages, SystemLanguage())
                ?? config.DefaultLanguage;
            _table = stringsJson != null && stringsJson.TryGetValue(Lang, out object t) ? Flatten(t) : new Dictionary<string, string>();
            _en = stringsJson != null && stringsJson.TryGetValue("en", out object e) ? Flatten(e) : new Dictionary<string, string>();
            if (_table.TryGetValue("app.name", out string localized) && localized.Trim().Length > 0) _appName = localized;
        }

        /// <summary>Best entry of <paramref name="available"/> for a culture name like "zh-CN" / "fr-FR" (exact, then same language).</summary>
        public static string Match(IList<string> available, string wanted)
        {
            if (available == null || string.IsNullOrWhiteSpace(wanted)) return null;
            string exact = available.FirstOrDefault(a => string.Equals(a, wanted, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
            string primary = wanted.Split('-', '_')[0];
            return available.FirstOrDefault(a => string.Equals(a.Split('-', '_')[0], primary, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Windows display language as a culture name ("zh-CN", "en-US", …).</summary>
        public static string SystemLanguage()
        {
            try
            {
                return new CultureInfo(Native.GetUserDefaultUILanguage()).Name;
            }
            catch (Exception)
            {
                return "en";
            }
        }

        /// <summary>The localized app name ({app}).</summary>
        public static string AppName => _appName;

        static readonly Regex Placeholder = new Regex(@"\{(\w+)\}", RegexOptions.Compiled);

        /// <summary>T("log.target", "dir", dir): text for key with named placeholders filled in ({app} is always available).</summary>
        public static string T(string key, params object[] vars)
        {
            if (!_table.TryGetValue(key, out string text) && !_en.TryGetValue(key, out text) && !Builtin.TryGetValue(key, out text))
                text = key;
            return Fill(text, vars);
        }

        public static string Fill(string text, params object[] vars)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal) { ["app"] = _appName };
            for (int i = 0; i + 1 < vars.Length; i += 2)
                values[Convert.ToString(vars[i], CultureInfo.InvariantCulture)] = vars[i + 1] is IFormattable f
                    ? f.ToString(null, CultureInfo.InvariantCulture)
                    : Convert.ToString(vars[i + 1], CultureInfo.InvariantCulture);
            return Placeholder.Replace(text, m => values.TryGetValue(m.Groups[1].Value, out string v) ? v : m.Value);
        }

        /// <summary>The whole table for the page: English underneath, the chosen language on top, app.name always set.</summary>
        public static Dictionary<string, object> PageTable()
        {
            var result = new Dictionary<string, object>();
            foreach (var kv in Builtin) result[kv.Key] = kv.Value;
            foreach (var kv in _en) result[kv.Key] = kv.Value;
            foreach (var kv in _table) result[kv.Key] = kv.Value;
            result["app.name"] = _appName;
            return result;
        }
    }
}
