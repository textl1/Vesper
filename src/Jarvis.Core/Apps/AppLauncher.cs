using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace Jarvis.Core.Apps
{
    /// <summary>
    /// </summary>
    public static class AppLauncher
    {
        /// <summary>Запускает цель: URL в браузере, .lnk/.exe через ShellExecute, steam:// через ShellExecute.</summary>
        public static void Launch(string target)
        {
            if (target.StartsWith("http://") || target.StartsWith("https://"))
            {
                var psi = new ProcessStartInfo(target) { UseShellExecute = true };
                Process.Start(psi);
            }
            else if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                // ShellExecute понимает и exe, и ярлыки, и steam:// и др. протоколы
                var psi = new ProcessStartInfo(target) { UseShellExecute = true };
                Process.Start(psi);
            }
            else
            {
                // Linux/macOS
                string cmd = Environment.OSVersion.Platform == PlatformID.Unix && File.Exists("/usr/bin/open") ? "open" : "xdg-open";
                Process.Start(new ProcessStartInfo(cmd, target) { UseShellExecute = true });
            }
        }

        /// <summary>
        /// «кс и стим», «дискорд, ютуб» → открывает всё по очереди.
        /// Возвращает текст ответа пользователю.
        /// </summary>
        public static string OpenApp(string phrase)
        {
            var parts = SplitPhrase(phrase);
            if (parts.Count == 0)
                return "Что именно открыть, сэр?";

            var opened = new List<string>();
            var unknown = new List<string>();
            var errors = new List<string>();
            var found = new List<(string target, string label)>();

            foreach (var part in parts)
            {
                var res = AppCatalog.Resolve(part);
                if (res != null)
                    found.Add(res.Value);
                else if (AppCatalog.Tokens(part).Count > 0)
                    unknown.Add(string.Join(" ", AppCatalog.Tokens(part)));
            }

            // Если просят и Steam, и игру — Steam идёт первым
            found.Sort((a, b) => (a.target == "steam://open/main" ? 0 : 1).CompareTo(b.target == "steam://open/main" ? 0 : 1));

            bool steamAsked = found.Any(x => x.target == "steam://open/main");

            foreach (var (target, label) in found)
            {
                try
                {
                    string curLabel = label;
                    if (target.StartsWith("steam://rungameid") && !steamAsked && !SteamRunning())
                        curLabel = label + " (Steam запустится сам)";

                    Launch(target);
                    opened.Add(curLabel);

                    if (found.Count > 1 && target.StartsWith("steam://"))
                        System.Threading.Thread.Sleep(4000); // даём Steam время подняться
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    errors.Add($"{label}: {e.Message}");
                }
            }

            var outParts = new List<string>();
            if (opened.Count > 0)
                outParts.Add("Открываю " + string.Join(" и ", opened) + ".");
            if (unknown.Count > 0)
                outParts.Add($"Не знаю «{string.Join("», «", unknown)}». Добавьте это в файл jarvis_apps.json рядом с server.py, и я буду открывать.");
            if (errors.Count > 0)
                outParts.Add("Не получилось: " + string.Join("; ", errors) + ". Возможно, программа не установлена.");

            return outParts.Count > 0 ? string.Join(" ", outParts) : "Что именно открыть, сэр?";
        }

        private static List<string> SplitPhrase(string phrase)
        {
            var result = new List<string>();
            foreach (var p in System.Text.RegularExpressions.Regex.Split(phrase.Trim(),
                @"\s+(?:и|а также|плюс|потом|затем)\s+|\s*,\s*"))
            {
                if (!string.IsNullOrWhiteSpace(p)) result.Add(p);
            }
            return result;
        }

        public static bool SteamRunning()
        {
            try
            {
                return Process.GetProcessesByName("steam").Length > 0;
            }
            catch
            {
                return true; // Если не можем проверить — считаем, что запущен (как в Python)
            }
        }
    }
}
