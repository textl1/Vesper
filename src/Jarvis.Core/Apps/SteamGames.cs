using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Jarvis.Core.Apps
{
    /// <summary>
    /// </summary>
    public static class Steam
    {
        private static readonly Dictionary<string, (string Name, string AppId)> Cache = new Dictionary<string, (string, string)>();
        private static DateTime _at = DateTime.MinValue;

        public static Dictionary<string, (string Name, string AppId)> GetGames()
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT)
                return new Dictionary<string, (string, string)>();

            if ((DateTime.UtcNow - _at).TotalMinutes < 5 && Cache.Count > 0)
                return Cache;

            var items = new Dictionary<string, (string, string)>();
            try
            {
                string root = null;
                // Ищем SteamPath в реестре
                foreach (var (hive, key, val) in new[] {
                    (RegistryHive.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
                    (RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath")
                })
                {
                    try
                    {
                        using var k = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64).OpenSubKey(key);
                        if (k != null)
                        {
                            root = k.GetValue(val) as string;
                            if (!string.IsNullOrEmpty(root)) break;
                        }
                    }
                    catch { }
                }

                if (root == null) return items;

                var libs = new List<string> { System.IO.Path.Combine(root, "steamapps") };
                try
                {
                    string vdf = File.ReadAllText(System.IO.Path.Combine(root, "steamapps", "libraryfolders.vdf"));
                    foreach (Match m in Regex.Matches(vdf, @"\""path""\s+\""([^""]+)\"""))
                    {
                        libs.Add(System.IO.Path.Combine(m.Groups[1].Value.Replace("\\\\", "\\"), "steamapps"));
                    }
                }
                catch { }

                foreach (string lib in libs.Distinct())
                {
                    try
                    {
                        foreach (string acf in Directory.EnumerateFiles(lib, "appmanifest_*.acf"))
                        {
                            string txt = File.ReadAllText(acf);
                            var a = Regex.Match(txt, @"\""appid""\s+\""(\d+)\""");
                            var n = Regex.Match(txt, @"\""name""\s+\""([^""]+)\""");
                            if (a.Success && n.Success &&
                                !Regex.IsMatch(n.Groups[1].Value, @"redistributable|steamworks|proton|runtime", RegexOptions.IgnoreCase))
                            {
                                items[n.Groups[1].Value.ToLowerInvariant()] = (n.Groups[1].Value, a.Groups[1].Value);
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }

            _at = DateTime.UtcNow;
            Cache.Clear();
            foreach (var kv in items) Cache[kv.Key] = kv.Value;
            return Cache;
        }

        /// <summary>Ищет игру по фразе. Возвращает (название, appid) или null.</summary>
        public static (string Name, string AppId)? FindGame(string phrase)
        {
            var cands = new HashSet<string> { phrase.ToLowerInvariant(), AppCatalog.Translit(phrase) };
            string bestName = null, bestId = null;
            double bestScore = 0.0;

            foreach (var kv in GetGames())
            {
                string name = kv.Value.Name;
                string appid = kv.Value.AppId;
                var words = new List<string> { name };
                foreach (System.Text.RegularExpressions.Match m in Regex.Matches(name, @"[a-zа-я0-9]+"))
                {
                    string ws = m.Value;
                    if (ws.Length >= 4) words.Add(ws);
                }

                foreach (var c in cands)
                {
                    foreach (var w in words)
                    {
                        double score = c == w ? 1.0 : Similarity(c, w);
                        if (score > bestScore)
                        {
                            bestName = name; bestId = appid; bestScore = score;
                        }
                    }
                }
            }

            return bestScore >= 0.75 ? (bestName, bestId) : null;
        }

        /// <summary>Алгоритм Дамперау-Левенштейна (замена difflib.SequenceMatcher.ratio).</summary>
        public static double Similarity(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0.0;
            if (a == b) return 1.0;
            int la = a.Length, lb = b.Length;
            if (la == 0 || lb == 0) return 0.0;

            // Расстояние Левенштейна
            var prev = new int[lb + 1];
            var curr = new int[lb + 1];
            for (int j = 0; j <= lb; j++) prev[j] = j;

            for (int i = 1; i <= la; i++)
            {
                curr[0] = i;
                for (int j = 1; j <= lb; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
                }
                (prev, curr) = (curr, prev);
            }

            int dist = prev[lb];
            return 1.0 - (double)dist / Math.Max(la, lb);
        }
    }
}
