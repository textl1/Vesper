using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Jarvis.App
{
    /// <summary>
    /// Настройки в локальном JSON (settings.json рядом с exe): ключи LLM/STT, URL, модель.
    /// </summary>
    public static class SettingsStore
    {
        private static readonly string Path = System.IO.Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory, "settings.json");

        public static Dictionary<string, string> Load()
        {
            try
            {
                if (File.Exists(Path))
                {
                    var d = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path))
                            ?? new Dictionary<string, string>();
                    // совместимость со старыми настройками: JARVIS_* читаем как VESPER_*
                    foreach (var kv in d.ToList())
                        if (kv.Key.StartsWith("JARVIS_", StringComparison.OrdinalIgnoreCase))
                        {
                            string nk = "VESPER_" + kv.Key.Substring(7);
                            if (!d.ContainsKey(nk)) d[nk] = kv.Value;
                        }
                    return d;
                }
            }
            catch { }
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        public static void Save(Dictionary<string, string> data)
        {
            try
            {
                File.WriteAllText(Path, JsonSerializer.Serialize(data,
                    new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }

        public static string Get(string key) =>
            Load().TryGetValue(key, out var v) ? v : "";

        public static void Set(string key, string value)
        {
            var d = Load();
            d[key] = value;
            Save(d);
        }

        /// <summary>Секретные ключи из settings.json → переменные окружения (LLM/STT для Jarvis.Core).</summary>
        public static void ApplyKeys()
        {
            foreach (var kv in Load())
                if ((kv.Key.IndexOf("KEY", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     kv.Key.IndexOf("TOKEN", StringComparison.OrdinalIgnoreCase) >= 0) && !string.IsNullOrEmpty(kv.Value))
                    Environment.SetEnvironmentVariable(kv.Key, kv.Value);
        }
    }
}
