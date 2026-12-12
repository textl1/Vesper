using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Jarvis.Core.Config
{
    /// <summary>
    /// </summary>
    public static class JarvisConfig
    {
        public static string BaseDir { get; set; } = AppDomain.CurrentDomain.BaseDirectory;

        public static string Path(string fileName) => System.IO.Path.Combine(BaseDir, fileName);

        public static T Load<T>(string fileName, T defaultValue)
        {
            try
            {
                string p = Path(fileName);
                if (!File.Exists(p)) return defaultValue;
                string json = File.ReadAllText(p, new System.Text.UTF8Encoding(false));
                return JsonSerializer.Deserialize<T>(json) ?? defaultValue;
            }
            catch
            {
                return defaultValue;
            }
        }

        public static void Save<T>(string fileName, T data)
        {
            try
            {
                string json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(Path(fileName), json, new System.Text.UTF8Encoding(false));
            }
            catch { }
        }

        public static bool Exists(string fileName) => File.Exists(Path(fileName));

        public static DateTime GetMtime(string fileName)
        {
            try { return File.GetLastWriteTimeUtc(Path(fileName)); }
            catch { return DateTime.MinValue; }
        }
    }
}
