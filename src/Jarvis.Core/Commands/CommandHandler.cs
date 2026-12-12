using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Jarvis.Core.Ai;
using Jarvis.Core.Features;

namespace Jarvis.Core.Commands
{
    /// <summary>
    /// PIN-защита опасных команд → цепочки «и/потом» → подтверждения «да» → PRE-обработчики
    /// (обучение командам, факты, утренняя сводка, экран, заметки, сеть, музыка, погода/время,
    /// окна по имени, свои сценарии) → базовые маршруты → NLU/чат через LLM с историей.
    /// </summary>
    public static class CommandHandler
    {
        private static readonly PlusFeatures Plus = new();
        private static AiIntentClient? _ai;

        private static readonly List<Func<string, bool, string?>> Routes = new()
        {
            // сначала системы/подтверждения — они не должны утечь в поиск и ввод текста
            (t, f) => SystemCommands.Reply(t, f),
            // программы, браузер, Steam, игры — до мультимедиа, чтобы «открой/закрой» не утекало дальше
            (t, f) => AppCommands.Reply(t),
            // мультимедиа: громкость/яркость, поиск, YouTube, ввод, клавиши, мышь
            (t, f) => MediaCommands.VolumeReply(t),
            (t, f) => MediaCommands.SearchReply(t),
            (t, f) => MediaCommands.YoutubeReply(t, f),
            (t, f) => MediaCommands.TypeReply(t, f),
            (t, f) => MediaCommands.PressReply(t, f),
            (t, f) => MediaCommands.MouseReply(t),
            // память ключ-значение и таймер учёбы
            (t, f) => MemoryReply(t),
            (t, f) => StudyTimerReply(t),
        };

        public static void SetAi(AiIntentClient ai)
        {
            _ai = ai;
            ExtraCommands.Ai = ai;
        }

        /// <summary>Ответ на фразу пользователя или null, если команда не наша.</summary>
        public static string? Route(string text, bool panelFocused = true, List<ChatMsg>? history = null)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            return RouteCore(text, panelFocused, chained: false, bypassPin: false, allowAi: true, history, depth: 0);
        }

        private static string? RouteCore(string text, bool panel, bool chained, bool bypassPin, bool allowAi,
                                         List<ChatMsg>? history, int depth)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;

            if (!bypassPin && !chained)
            {
                string? g = ExtraCommands.GuardReply(text,
                    saved => RouteCore(saved, panel, chained: false, bypassPin: true, allowAi: false, history, depth));
                if (g != null) return g;
            }

            // цепочки «… и …», «… потом …» (каждая часть — отдельно, без повторного guard/цепочек)
            if (!chained)
            {
                string? chain = ExtraCommands.ChainReply(text, panel,
                    (part, p) => RouteCore(part, p, chained: true, bypassPin: true, allowAi: false, history, depth));
                if (chain != null) return chain;
            }

            // отложенное подтверждение «да/нет» (удаление заметок, выключение Wi-Fi)
            string? conf = ExtraCommands.ConfirmReply(text);
            if (conf != null) return conf;

            string? r =
                Safe(() => ExtraCommands.LearnReply(text)) ??
                Safe(() => ExtraCommands.MyCmdsReply(text)) ??
                Safe(() => ExtraCommands.FactsReply(text)) ??
                Safe(() => ExtraCommands.MorningReply(text)) ??
                Safe(() => ExtraCommands.SelectedReply(text)) ??
                Safe(() => ExtraCommands.ScreenReply(text, panel)) ??
                Safe(() => ExtraCommands.NotesReply(text)) ??
                Safe(() => ExtraCommands.NetReply(text)) ??
                Safe(() => ExtraCommands.MusicReply(text)) ??
                Safe(() => ExtraCommands.TimeDateWeatherReply(text)) ??
                Safe(() => ExtraCommands.WindowsByNameReply(text)) ??
                Safe(() => ExtraCommands.CustomReply(text, panel));
            if (r != null) return r;

            // базовые маршруты
            foreach (var route in Routes)
            {
                string? reply;
                try { reply = route(text, panel); }
                catch (Exception e) { reply = "Не получилось выполнить команду: " + e.Message; }
                if (reply != null) return reply;
            }

            // нестандартная фраза: LLM либо возвращает каноническую команду, либо отвечает текстом (с историей)
            if (allowAi && _ai != null && depth < 2)
            {
                try
                {
                    string? resolved = _ai.Resolve(text, history);
                    if (resolved == null) return null;
                    if (!string.Equals(resolved.Trim(), text.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        string? reply2 = RouteCore(resolved, panel, chained: false, bypassPin, allowAi: false, history, depth + 1);
                        if (reply2 != null) return reply2;   // каноническая команда пошла по локальным маршрутам
                    }
                    return resolved;                            // свободный ответ модели
                }
                catch (Exception e) { return "Не получилось обратиться к нейросети: " + e.Message; }
            }
            return null;
        }

        private static string? Safe(Func<string?> fn)
        {
            try { return fn(); }
            catch (Exception e) { return "Не получилось выполнить команду: " + e.Message; }
        }

        /// <summary>«запомни X как Y» / «вспомни X» / «забудь X».</summary>
        private static string? MemoryReply(string text)
        {
            var m = Regex.Match(text, @"запомни\s+(.+?)\s+как\s+(.+)", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                Plus.Remember(m.Groups[1].Value.Trim(), m.Groups[2].Value.Trim());
                return $"Запомнил: {m.Groups[1].Value.Trim()} — {m.Groups[2].Value.Trim()}";
            }

            m = Regex.Match(text, @"вспомни\s+(.+)", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var v = Plus.Recall(m.Groups[1].Value.Trim());
                return v == null ? "Не помню такого." : v;
            }

            m = Regex.Match(text, @"забудь\s+(.+)", RegexOptions.IgnoreCase);
            if (m.Success && !Regex.IsMatch(m.Groups[1].Value, @"^\s*команду\b", RegexOptions.IgnoreCase))
                return Plus.Forget(m.Groups[1].Value.Trim()) ? "Забыл." : "Такого не было в памяти.";

            return null;
        }

        /// <summary>«таймер учёбы на 25 минут».</summary>
        private static string? StudyTimerReply(string text)
        {
            var m = Regex.Match(text, @"таймер\s+учёбы\s+на\s+(\d+)\s*(?:мин|минут)", RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            Plus.StartStudyTimer(int.Parse(m.Groups[1].Value),
                () => Plus.Speak("Учёба закончена, сделай перерыв"));
            return $"Таймер учёбы на {m.Groups[1].Value} минут запущен.";
        }
    }
}
