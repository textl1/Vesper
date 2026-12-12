using System;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Jarvis.Core.Apps;

namespace Jarvis.Core.Commands
{
    /// <summary>
    /// </summary>
    public static class AppCommands
    {
        /// <summary>
        /// «открой кс», «запусти стим и дискорд», «открой браузер», «закрой дискорд».
        /// null — фраза не наша.
        /// </summary>
        public static string? Reply(string t)
        {
            var m = Regex.Match(t, @"^(?:пожалуйста[, ]+)?(?:открой|запусти|включи|открыть|запустить)\s+(.+)$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                string what = m.Groups[1].Value.Trim();
                try { return AppLauncher.OpenApp(what); }
                catch (Exception e) { return "Не получилось открыть: " + e.Message; }
            }

            m = Regex.Match(t, @"^(?:пожалуйста[, ]+)?закрой\s+(.+)$", RegexOptions.IgnoreCase);
            if (m.Success)
                return CloseReply(m.Groups[1].Value.Trim());

            return null;
        }

        /// <summary>Закрыть программу по имени (для шагов сценариев и «выйди из …»).</summary>
        public static string CloseByName(string what) => CloseReply(what);

        /// <summary>«закрой дискорд», «закрой стим», «закрой cs2» — по имени процесса из каталога/Steam.</summary>
        private static string CloseReply(string what)
        {
            string proc = GuessProcess(what);
            if (proc == null)
                return $"Не знаю, что закрывать: «{what}». Скажите, например: «закрой дискорд».";

            int killed;
            try { killed = Process.GetProcessesByName(proc).Length; }
            catch { killed = -1; }
            if (killed <= 0)
                return $"«{what}» сейчас не запущен.";

            try
            {
                foreach (var p in Process.GetProcessesByName(proc))
                {
                    try { if (!p.CloseMainWindow()) p.Kill(true); }
                    catch { try { p.Kill(true); } catch { } }
                }
                return $"Закрываю: {what}.";
            }
            catch (Exception e) { return "Не получилось закрыть: " + e.Message; }
        }

        /// <summary>Имя процесса по слову из фразы: сначала каталог, потом игры Steam.</summary>
        private static string? GuessProcess(string what)
        {
            foreach (var (aliases, target, _) in AppCatalog.Apps)
                foreach (var a in aliases)
                    if (what.IndexOf(a, StringComparison.OrdinalIgnoreCase) >= 0)
                        return ProcessOf(target);

            var game = Steam.FindGame(what);
            if (game != null)
                return game.Value.Name.Split()[0].ToLowerInvariant();

            return what.Split()[0].ToLowerInvariant();
        }

        /// <summary>Имя процесса по цели запуска (steam:// → steam, discord:// → discord, иначе «откуда взялось»).</summary>
        private static string? ProcessOf(string target) => target switch
        {
            "steam://open/main" => "steam",
            "discord://" => "discord",
            "tg://" => "telegram",
            "spotify:" => "spotify",
            "com.epicgames.launcher://" => "epicgameslauncher",
            "battlenet://" => "battle.net",
            "uplay://" => "uplay",
            "goggalaxy://" => "goggalaxy",
            "ms-clock:" => "clock",
            "ms-settings:" => "systemsettings",
            "taskmgr" or "taskmgr.exe" => "taskmgr",
            "calc" or "calc.exe" => "calculator",
            "notepad" or "notepad.exe" => "notepad",
            "explorer" or "explorer.exe" => "explorer",
            "mspaint" or "mspaint.exe" => "mspaint",
            "cmd" or "cmd.exe" => "cmd",
            "winword" or "winword.exe" => "winword",
            "excel" or "excel.exe" => "excel",
            "powerpnt" or "powerpnt.exe" => "powerpnt",
            "opera" or "opera.exe" => "opera",
            "zoom" or "zoom.exe" => "zoom",
            "skype" or "skype.exe" => "skype",
            "chrome" or "chrome.exe" => "chrome",
            "msedge" or "msedge.exe" => "msedge",
            "firefox" or "firefox.exe" => "firefox",
            "wordpad" or "wordpad.exe" => "wordpad",
            _ => null,
        };
    }
}
