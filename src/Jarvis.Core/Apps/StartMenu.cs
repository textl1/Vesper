using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jarvis.Core.Apps
{
    /// <summary>
    /// </summary>
    public static class StartMenu
    {
        private static readonly Dictionary<string, string> Cache = new Dictionary<string, string>();
        private static DateTime _at = DateTime.MinValue;

        public static Dictionary<string, string> GetShortcuts()
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT)
                return new Dictionary<string, string>();

            if ((DateTime.UtcNow - _at).TotalMinutes < 5 && Cache.Count > 0)
                return Cache;

            var items = new Dictionary<string, string>();
            foreach (string d in new[] {
                Environment.ExpandEnvironmentVariables(@"%ProgramData%\Microsoft\Windows\Start Menu\Programs"),
                Environment.ExpandEnvironmentVariables(@"%AppData%\Microsoft\Windows\Start Menu\Programs")
            })
            {
                try
                {
                    foreach (string p in Directory.EnumerateFiles(d, "*.lnk", SearchOption.AllDirectories))
                    {
                        string n = System.IO.Path.GetFileNameWithoutExtension(p).ToLowerInvariant();
                        if (Regex.IsMatch(n, @"uninstall|удалить|удаление|readme")) continue;
                        items[n] = p;
                    }
                }
                catch { }
            }

            _at = DateTime.UtcNow;
            Cache.Clear();
            foreach (var kv in items) Cache[kv.Key] = kv.Value;
            return Cache;
        }

        /// <summary>Ищет ярлык по фразе. Возвращает (название, путь) или null.</summary>
        public static (string Name, string Path)? FindShortcut(string phrase)
        {
            var cands = new HashSet<string> { phrase.ToLowerInvariant(), AppCatalog.Translit(phrase) };
            string bestName = null, bestPath = null;
            double bestScore = 0.0;

            foreach (var (name, path) in GetShortcuts())
            {
                var words = new List<string> { name };
                foreach (Match m in Regex.Matches(name, @"[a-zа-я0-9]+"))
                    words.Add(m.Value);

                foreach (var c in cands)
                {
                    foreach (var w in words)
                    {
                        double score = c == w ? 1.0 : Steam.Similarity(c, w);
                        if (score > bestScore)
                        {
                            bestName = name; bestPath = path; bestScore = score;
                        }
                    }
                }
            }

            return bestScore >= 0.78 ? (bestName, bestPath) : null;
        }
    }
}
